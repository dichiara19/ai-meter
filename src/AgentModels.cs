using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace AIMeter
{
    /// <summary>
    /// What a coding agent's own model list says about a model: whether it can call tools, its context window, its
    /// reply size and the price the agent charges it at. Values the list does not give are null or 0.
    /// </summary>
    internal sealed class AgentModel
    {
        public string Id;
        public bool? Tools, Reasoning;
        public long Context, MaxOutput;
        /// <summary>Dollars per million tokens, from the agent's list; null when it gives none.</summary>
        public double? InputPrice, OutputPrice;
        /// <summary>The list's own rank, lower first, where it gives one (Codex's priority); 0 when it does not.</summary>
        public int Order;
        /// <summary>The name the list shows; null when it gives none.</summary>
        public string Name;
        /// <summary>The address the agent sends the model's requests to, where its list names one (Pi's models.json); null otherwise.</summary>
        public string BaseUrl;
        /// <summary>The reasoning efforts the list says the model takes, weakest first; empty for none, null when it does not say.</summary>
        public string[] Efforts;

        public bool Priced { get { return (InputPrice ?? 0) > 0 || (OutputPrice ?? 0) > 0; } }
    }

    /// <summary>
    /// Where an agent keeps its model list (agents/*.json, "models"): a file under its home or its npm package, its
    /// format, and the agent versions whose file layout was checked. {provider} is the alias the agent keeps the
    /// service's key under.
    /// </summary>
    internal sealed class AgentModelSource
    {
        public string Format, File;
        public string[] Versions = new string[0];

        public static AgentModelSource FromJson(Dictionary<string, object> d)
        {
            string format = Json.Str(d, "format"), file = Json.Str(d, "file");
            if (format == null || file == null || !AgentModels.Formats.Contains(format)) return null;
            // Only a file under the agent's home or package, without stepping out of it.
            if (!(file.StartsWith("{home}/", StringComparison.Ordinal) || file.StartsWith("{package}/", StringComparison.Ordinal)) || file.Split('/').Contains("..")) return null;
            return new AgentModelSource { Format = format, File = file, Versions = ServiceDefinition.Strings(d, "versions").ToArray() };
        }

        /// <summary>Versions in the same notation as dispatch places; no versions means any.</summary>
        public bool Covers(string version)
        {
            return Versions.Length == 0 || new DispatchPlace { Versions = Versions }.Verifies(version);
        }
    }

    /// <summary>
    /// Coding agents' own model lists, read from their files without running them, to fill in what a service's list
    /// leaves out (docs/MCP.md "Best-effort candidates"). This is the agent's knowledge, not the service's: candidates
    /// built on it are reported apart, as best effort. Two formats:
    /// - "pi": Pi's bundled catalogue, one file per provider, entries with id, provider, type ("chat" models are the
    ///   ones Pi runs as a coding agent, with tool calling), contextWindow, maxTokens, reasoning and cost;
    /// - "models.dev": the models.dev catalogue OpenCode caches, providers with models carrying tool_call, limit and cost;
    /// - "pi-custom": the user's own Pi configuration (~/.pi/agent/models.json): providers with a baseUrl and models
    ///   with id, name, contextWindow, maxTokens, reasoning, cost and perhaps a baseUrl of their own. It states no tool
    ///   support, so Tools stays null;
    /// - "codex": the list Codex caches of the models its ChatGPT sign-in offers (models with slug, display_name,
    ///   visibility, priority, context_window and supported_reasoning_levels), all under the provider "openai". Only
    ///   models it lists for people to pick (visibility "list") are kept; nothing else in the file is used.
    /// </summary>
    internal static class AgentModels
    {
        public static readonly string[] Formats = { "pi", "models.dev", "codex", "pi-custom" };

        private static readonly Dictionary<string, Tuple<DateTime, Dictionary<string, Dictionary<string, AgentModel>>>> Cache =
            new Dictionary<string, Tuple<DateTime, Dictionary<string, Dictionary<string, AgentModel>>>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The agent's model list file for a provider alias, as this PC sees it; null when the agent declares none, its
        /// version is outside the checked range, or the file is not there.
        /// </summary>
        public static string FileFor(RuntimeKind kind, string home, string package, string provider, string version)
        {
            var source = kind.Models;
            if (source == null || provider == null || !Regex.IsMatch(provider, @"^[A-Za-z0-9][A-Za-z0-9._-]*$")) return null;
            if (!source.Covers(version)) return null;
            string root = source.File.StartsWith("{home}/", StringComparison.Ordinal) ? home : package;
            if (root == null) return null;
            string relative = source.File.Substring(source.File.IndexOf('/') + 1).Replace("{provider}", provider);
            string path = Path.Combine(root, RuntimeKind.Local(relative));
            try { return File.Exists(path) ? path : null; }
            catch (ArgumentException) { return null; }
        }

        /// <summary>What the agent's list says about a model of a provider; null when it does not list the model.</summary>
        public static AgentModel Find(RuntimeAccess access, string model)
        {
            if (access == null || access.ModelsFile == null || model == null) return null;
            var byProvider = Load(access.ModelsFile, access.ModelsFormat);
            Dictionary<string, AgentModel> models;
            AgentModel m;
            return byProvider != null && byProvider.TryGetValue(access.Provider ?? "", out models) && models.TryGetValue(model, out m) ? m : null;
        }

        /// <summary>Every model the agent's list has for the access's provider, in the list's own order; empty when none.</summary>
        public static List<AgentModel> All(RuntimeAccess access)
        {
            if (access == null || access.ModelsFile == null) return new List<AgentModel>();
            var byProvider = Load(access.ModelsFile, access.ModelsFormat);
            Dictionary<string, AgentModel> models;
            if (byProvider == null || !byProvider.TryGetValue(access.Provider ?? "", out models)) return new List<AgentModel>();
            return models.Values.OrderBy(m => m.Order).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
        }

        /// <summary>A file's models by provider alias, cached until the file changes.</summary>
        private static Dictionary<string, Dictionary<string, AgentModel>> Load(string file, string format)
        {
            DateTime written;
            try { written = File.GetLastWriteTimeUtc(file); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            lock (Cache)
            {
                Tuple<DateTime, Dictionary<string, Dictionary<string, AgentModel>>> hit;
                if (Cache.TryGetValue(file, out hit) && hit.Item1 == written) return hit.Item2;
            }
            var parsed = Parse(Json.ParseFile(file), format);
            lock (Cache) Cache[file] = Tuple.Create(written, parsed);
            return parsed;
        }

        /// <summary>Models by provider alias, then by model id; null when the document is not in the format.</summary>
        internal static Dictionary<string, Dictionary<string, AgentModel>> Parse(Dictionary<string, object> doc, string format)
        {
            if (doc == null) return null;
            var result = new Dictionary<string, Dictionary<string, AgentModel>>(StringComparer.OrdinalIgnoreCase);
            Action<string, AgentModel> add = (provider, m) =>
            {
                Dictionary<string, AgentModel> models;
                if (!result.TryGetValue(provider, out models)) result[provider] = models = new Dictionary<string, AgentModel>(StringComparer.Ordinal);
                if (!models.ContainsKey(m.Id)) models[m.Id] = m;
            };
            if (format == "pi") foreach (var e in PiEntries(doc, 0)) add(Json.Str(e, "provider"), FromPi(e));
            else if (format == "models.dev")
            {
                foreach (var p in doc)
                {
                    var models = Json.Obj(p.Value as Dictionary<string, object>, "models");
                    if (models == null) continue;
                    foreach (var m in models)
                    {
                        var e = m.Value as Dictionary<string, object>;
                        if (e != null) add(p.Key, FromModelsDev(Json.Str(e, "id") ?? m.Key, e));
                    }
                }
            }
            else if (format == "codex")
            {
                var list = doc.ContainsKey("models") ? doc["models"] as object[] : null;
                if (list == null) return null;
                foreach (var e in list.OfType<Dictionary<string, object>>())
                {
                    string slug = Json.Str(e, "slug");
                    if (slug == null || Json.Str(e, "visibility") != "list") continue;
                    add("openai", new AgentModel
                    {
                        Id = slug, Name = Json.Str(e, "display_name"), Tools = true, Order = (int)(Json.Num(e, "priority") ?? int.MaxValue),
                        Context = (long)(Json.Num(e, "context_window") ?? 0),
                        Efforts = RuntimeKind.Objects(e, "supported_reasoning_levels").Select(l => Json.Str(l, "effort")).Where(Dispatch.Efforts.Contains).ToArray(),
                    });
                }
            }
            else if (format == "pi-custom")
            {
                var providers = Json.Obj(doc, "providers");
                if (providers == null) return null;
                foreach (var p in providers)
                {
                    var provider = p.Value as Dictionary<string, object>;
                    var list = provider != null && provider.ContainsKey("models") ? provider["models"] as object[] : null;
                    if (list == null) continue;
                    foreach (var e in list.OfType<Dictionary<string, object>>())
                    {
                        var m = FromPi(e);
                        m.Tools = null;
                        m.Name = Json.Str(e, "name");
                        m.BaseUrl = Json.Str(e, "baseUrl") ?? Json.Str(provider, "baseUrl");
                        if (m.Id != null) add(p.Key, m);
                    }
                }
            }
            else return null;
            return result;
        }

        /// <summary>
        /// The port of an address on this PC's loopback interface (127.0.0.1, localhost or ::1), or 0 for any other. Only
        /// such an address makes a model local: a paid service's look-alike model id never does.
        /// </summary>
        internal static int LoopbackPort(string baseUrl)
        {
            Uri uri;
            if (string.IsNullOrEmpty(baseUrl) || !Uri.TryCreate(baseUrl, UriKind.Absolute, out uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return 0;
            // Uri writes ::1 in full, so addresses are compared as addresses.
            IPAddress address;
            bool loopback = string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                (IPAddress.TryParse(uri.DnsSafeHost, out address) && (address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback)));
            return loopback ? uri.Port : 0;
        }

        /// <summary>Pi's entries: objects with an id and a provider, at any depth (Pi groups them by API).</summary>
        private static IEnumerable<Dictionary<string, object>> PiEntries(Dictionary<string, object> node, int depth)
        {
            if (depth > 4) yield break;
            foreach (var v in node.Values.OfType<Dictionary<string, object>>())
            {
                if (Json.Str(v, "id") != null && Json.Str(v, "provider") != null) yield return v;
                else foreach (var e in PiEntries(v, depth + 1)) yield return e;
            }
        }

        private static AgentModel FromPi(Dictionary<string, object> e)
        {
            string type = Json.Str(e, "type");
            var cost = Json.Obj(e, "cost");
            return new AgentModel
            {
                Id = Json.Str(e, "id"),
                Tools = type == null ? (bool?)null : type == "chat",
                Reasoning = e.ContainsKey("reasoning") ? Json.Bool(e, "reasoning") : (bool?)null,
                Context = (long)(Json.Num(e, "contextWindow") ?? 0), MaxOutput = (long)(Json.Num(e, "maxTokens") ?? 0),
                InputPrice = Json.Num(cost, "input"), OutputPrice = Json.Num(cost, "output"), Efforts = PiEfforts(e),
            };
        }

        /// <summary>
        /// The efforts Pi applies to a model, by its own rule (getSupportedThinkingLevels, the same in 1.5.2 and 1.12.0): a
        /// model that reasons takes every level but xhigh and max, which need an entry in its thinkingLevelMap; a null
        /// entry takes a level out. Pi replaces any other level without a word, so it must not be offered.
        /// </summary>
        private static string[] PiEfforts(Dictionary<string, object> e)
        {
            if (!e.ContainsKey("reasoning")) return null;
            if (!Json.Bool(e, "reasoning")) return new string[0];
            var map = Json.Obj(e, "thinkingLevelMap") ?? new Dictionary<string, object>();
            return Dispatch.Efforts.Where(level => map.ContainsKey(level) ? map[level] != null : level != "xhigh" && level != "max").ToArray();
        }

        private static AgentModel FromModelsDev(string id, Dictionary<string, object> e)
        {
            var limit = Json.Obj(e, "limit");
            var cost = Json.Obj(e, "cost");
            return new AgentModel
            {
                Id = id,
                Tools = e.ContainsKey("tool_call") ? Json.Bool(e, "tool_call") : (bool?)null,
                Reasoning = e.ContainsKey("reasoning") ? Json.Bool(e, "reasoning") : (bool?)null,
                Context = (long)(Json.Num(limit, "context") ?? 0), MaxOutput = (long)(Json.Num(limit, "output") ?? 0),
                InputPrice = Json.Num(cost, "input"), OutputPrice = Json.Num(cost, "output"),
            };
        }
    }
}
