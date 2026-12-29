using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AIMeter
{
    /// <summary>
    /// Candidates on models served on this PC (docs/MCP.md, "Local models"): a model an agent is configured to call at a
    /// loopback address (Pi's models.json, "local_models" in its definition) that a local server AI Meter sees answers
    /// for on that port, loaded or started on demand (LocalOffer). They cost nothing and draw on no one's quota, so they
    /// come first (Ordered). The address decides, never the model id: a paid service's look-alike id is never local.
    /// </summary>
    internal static partial class Candidates
    {
        /// <summary>The billing a candidate states in list_candidates, besides FreeTier and IncludedInPlan.</summary>
        public const string BillingLocal = "local", BillingFree = "free";

        internal static readonly FreeStatus LocalStatus = new FreeStatus { Status = "confirmed_free", Kind = "local", Source = "configured" };

        private static readonly List<RateLimit> NoRates = new List<RateLimit>();

        /// <summary>local, free, free_tier or included_in_plan.</summary>
        internal static string BillingOf(Candidate c)
        {
            return c.Plan != null ? IncludedInPlan : c.Local != null ? BillingLocal : IsFreeTier(c.Model) ? FreeTier : BillingFree;
        }

        /// <summary>The pool of a local server: one task at a time, as a single card serves one model well.</summary>
        public static string LocalPool(int port) { return "local:" + port; }

        /// <summary>
        /// Add an access for each provider of the agent's own configuration with a model at a loopback address. The
        /// providers elsewhere in the file (paid services, perhaps with the same model ids) are left out here; models of
        /// a provider at another address are left out in SelectLocal.
        /// </summary>
        private static void AddLocal(RuntimeScan scan, RuntimeKind kind, WslPlace home, string program, IEnumerable<string> dirs)
        {
            string path = Path.Combine(home.Home, RuntimeKind.Local(kind.LocalModels.File.Substring("{home}/".Length)));
            if (!File.Exists(path)) return;
            var byProvider = AgentModels.Parse(Json.ParseFile(path), kind.LocalModels.Format);
            if (byProvider == null) return;
            bool inWsl = home.Distro != null;
            foreach (var p in byProvider.Where(x => x.Value.Values.Any(m => AgentModels.LoopbackPort(m.BaseUrl) > 0)).OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                // An opaque id like a key's, though no key is read or used: a local server needs none.
                var access = Access(p.Key, kind.Id, inWsl ? "wsl" : "windows", "local\n" + kind.Id + "\n" + home.Home);
                access.Local = true;
                access.Provider = p.Key;
                access.Distro = home.Distro;
                Locate(access, kind, home, program, dirs);
                if (!kind.LocalModels.Covers(access.Version)) return;
                access.ModelsFile = path;
                access.ModelsFormat = kind.LocalModels.Format;
                scan.Access.Add(access);
            }
        }

        /// <summary>Add the local candidates, or the reason each configured local model cannot take the task.</summary>
        private static void SelectLocal(Snapshot snap, RuntimeScan runtimes, Requirements req, DateTime now, LeaseBook leases, Selection result)
        {
            var server = snap.Providers.FirstOrDefault(p => p.Id == "local");
            var offers = server == null ? null : server.LocalOffers;
            var accesses = runtimes.Access.Where(a => a.Local && (req.Service == null || string.Equals(a.Service, req.Service, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(a => a.Service, StringComparer.Ordinal).ThenBy(a => a.Runtime, StringComparer.Ordinal).ThenBy(a => a.Where, StringComparer.Ordinal)
                .ThenBy(a => a.Distro, StringComparer.Ordinal);
            foreach (var a in accesses)
                foreach (var known in AgentModels.All(a))
                {
                    int port = AgentModels.LoopbackPort(known.BaseUrl);
                    if (port == 0) continue;   // A model of the same provider at a remote address: never local, whatever its id.
                    LocalOffer offer;
                    List<string> unverified;
                    string reason = LocalReason(offers, a, known, port, req, runtimes.WslReachesWindows, out offer, out unverified);
                    string pool = LocalPool(port);
                    var room = reason == null ? Room(a.Service, NoRates, now, leases, pool) : null;
                    if (reason == null && room.Blocking != null) reason = room.Blocking;
                    if (reason != null)
                    {
                        result.Exclude(a.Service, known.Id, reason, room == null ? null : room.Until);
                        continue;
                    }
                    var model = new FreeModel
                    {
                        Id = known.Id, Name = known.Name ?? known.Id, Context = offer.Context > 0 ? offer.Context : known.Context, MaxOutput = known.MaxOutput,
                        Tools = known.Tools == true, FeaturesUnknown = known.Tools == null, Reasoning = known.Reasoning == true, Free = LocalStatus,
                    };
                    var service = new ProviderState { Id = a.Service, Name = a.Service, Catalogue = new Catalogue { ReadAt = now, Pool = pool, Models = new List<FreeModel> { model } } };
                    result.Chosen.Add(new Candidate { Provider = service, Model = model, Access = a, Room = room, Pool = pool, Local = offer, Unverified = unverified });
                }
        }

        /// <summary>
        /// Why a configured local model cannot take the task; null when it can, with the server's offer and the facts
        /// that rest on no one's word (unverified).
        /// </summary>
        private static string LocalReason(List<LocalOffer> offers, RuntimeAccess a, AgentModel known, int port, Requirements req, bool wslReachesWindows,
            out LocalOffer offer, out List<string> unverified)
        {
            offer = null;
            unverified = new List<string>();
            if (offers == null) return "local_models_off";
            var onPort = offers.Where(o => o.Port == port).ToList();
            if (onPort.Count == 0) return "local_server_unreachable";
            // WSL forwards its servers to Windows' loopback address, but an agent in WSL reaches Windows' own servers
            // at its loopback address only with mirrored networking.
            if (a.Where == "wsl" && !wslReachesWindows) onPort = onPort.Where(o => o.Where == "WSL").ToList();
            if (onPort.Count == 0) return "local_server_not_reachable_from_wsl";
            offer = onPort.FirstOrDefault(o => o.Model == known.Id);
            if (offer == null) return "not_offered_by_local_server";
            if (offer.Text == false) return "not_text_model";
            if (known.Priced) return "agent_lists_price";   // The plugin would stop the agent at its first request.
            // Neither Pi's models.json nor llama-swap says whether a model calls tools. A task that needs them still gets
            // the model, with "tools" unverified as a best-effort candidate's would be, but without asking for consent:
            // a local model costs nothing, so a task that fails on it wastes only time. Only a stated "no" excludes it.
            if (req.Tools)
            {
                if (known.Tools == false) return "no_tools";
                if (known.Tools == null) unverified.Add("tools");
            }
            // The server's context is the one it was started with; the agent's is what it assumes.
            long context = offer.Context > 0 ? offer.Context : known.Context;
            if (req.MinContext > 0 && context < req.MinContext) return context == 0 ? "context_unknown" : "context_too_small";
            if (req.MinOutput > 0 && known.MaxOutput < req.MinOutput) return known.MaxOutput == 0 ? "output_unknown" : "output_too_small";
            return null;
        }

        /// <summary>Whether %USERPROFILE%\.wslconfig turns on mirrored networking, which lets WSL reach Windows' loopback address.</summary>
        internal static bool MirroredNetworking(string windowsHome)
        {
            try
            {
                string path = Path.Combine(windowsHome, ".wslconfig");
                return File.Exists(path) && Regex.IsMatch(File.ReadAllText(path), @"^\s*networkingMode\s*=\s*mirrored\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
        }
    }
}
