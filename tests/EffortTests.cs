using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AIMeter
{
    /// <summary>
    /// The reasoning effort a delegated task can ask for: which levels each agent and model takes, how describe_dispatch
    /// passes one, and that a level the agent would replace without a word is refused instead.
    /// </summary>
    internal static class EffortTests
    {
        internal static void Register(Action<string, Action> test)
        {
            test("Efforts are what the agent's definition verified, less what the model does not take", OfferedEfforts);
            test("Pi's levels follow its own rule: xhigh and max need an entry in the model's map, and null takes one out", PiLevels);
            test("describe_dispatch adds the effort after the agent's arguments, in every shell's list, and refuses any other", DescribedEffort);
            test("list_candidates gives each candidate's efforts, and describe_dispatch takes one through MCP", EffortTools);
            test("An effort option that could not carry the level, or names none, is ignored", UnusableDefinition);
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static string Join(IEnumerable<string> values) { return string.Join(",", values); }

        private static string ModelFile(string text)
        {
            string path = Path.Combine(Settings.Folder, "effort-models-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, text, new UTF8Encoding(false));
            return path;
        }

        private static RuntimeAccess PlanAgent(string service, string runtime)
        {
            var access = Candidates.PlanAccess(service, runtime, "wsl", "Test-1");
            access.Program = "/home/me/.local/bin/" + runtime;
            access.Home = "/home/me";
            return access;
        }

        private static RuntimeAccess Codex()
        {
            var access = PlanAgent("openai", "codex");
            access.ModelsFormat = "codex";
            access.ModelsFile = ModelFile("{ \"models\": [" +
                "{ \"slug\": \"gpt-a\", \"visibility\": \"list\", \"priority\": 1, \"supported_reasoning_levels\": [ { \"effort\": \"medium\" }, { \"effort\": \"low\" }, { \"effort\": \"ultra\" } ] }," +
                "{ \"slug\": \"gpt-b\", \"visibility\": \"list\", \"priority\": 2 } ] }");
            return access;
        }

        /// <summary>The user's Pi in WSL with an OpenRouter key and Pi's own list of models.</summary>
        private static RuntimeAccess Pi()
        {
            var access = Candidates.Access("openrouter", "pi", "wsl", "key-openrouter-0123456789");
            access.Provider = "openrouter";
            access.Distro = "Test-1";
            access.Program = "/home/me/.npm-global/bin/pi";
            access.ModelsFormat = "pi";
            access.ModelsFile = ModelFile("{ \"chat\": {" +
                "\"a\": { \"id\": \"thinks\", \"provider\": \"openrouter\", \"type\": \"chat\", \"reasoning\": true }," +
                "\"b\": { \"id\": \"mapped\", \"provider\": \"openrouter\", \"type\": \"chat\", \"reasoning\": true, \"thinkingLevelMap\": { \"minimal\": null, \"low\": \"low\", \"max\": \"xhigh\" } }," +
                "\"c\": { \"id\": \"answers\", \"provider\": \"openrouter\", \"type\": \"chat\", \"reasoning\": false }," +
                "\"d\": { \"id\": \"silent\", \"provider\": \"openrouter\", \"type\": \"chat\" } } }");
            return access;
        }

        private static void OfferedEfforts()
        {
            var claude = PlanAgent("claude", "claude");
            foreach (var model in Agents.Get("claude").Plan.Models)
                Assert(Join(Dispatch.EffortsOf(claude, model.Id)) == "low,medium,high,xhigh,max", "Claude Code's efforts for " + model.Id + " are wrong.");
            var codex = Codex();
            Assert(Join(Dispatch.EffortsOf(codex, "gpt-a")) == "low,medium", "Codex's efforts must be those of the model that the definition knows, weakest first: " + Join(Dispatch.EffortsOf(codex, "gpt-a")));
            Assert(Dispatch.EffortsOf(codex, "gpt-b").Count == 0, "A model whose list states no level was given some.");
            var agy = PlanAgent("antigravity", "antigravity");
            Assert(Join(Dispatch.EffortsOf(agy, "gemini-4-neon-high")) == "high" && Join(Dispatch.EffortsOf(agy, "gemini-4-hydrogen-low")) == "low", "An Antigravity model id names its effort.");
            foreach (var model in Agents.Get("antigravity").Plan.Models)
                Assert(model.Efforts.Length == 1 && model.Id.EndsWith("-" + model.Efforts[0], StringComparison.Ordinal), model.Id + " does not state the effort its id names.");
            var openCode = Candidates.Access("openrouter", "opencode", "wsl", "key-openrouter-0123456789");
            Assert(Dispatch.EffortsOf(openCode, "thinks").Count == 0, "OpenCode's effort was not verified, but was offered.");
        }

        private static void PiLevels()
        {
            var pi = Pi();
            Assert(Join(Dispatch.EffortsOf(pi, "thinks")) == "minimal,low,medium,high", "A reasoning model without a map: " + Join(Dispatch.EffortsOf(pi, "thinks")));
            Assert(Join(Dispatch.EffortsOf(pi, "mapped")) == "low,medium,high,max", "A reasoning model with a map: " + Join(Dispatch.EffortsOf(pi, "mapped")));
            foreach (var model in new[] { "answers", "silent", "unlisted" })
                Assert(Dispatch.EffortsOf(pi, model).Count == 0, "Pi would ignore an effort for \"" + model + "\", but it was offered.");
            pi.ModelsFile = null;
            Assert(Dispatch.EffortsOf(pi, "thinks").Count == 0, "Without Pi's model list nothing says the model reasons.");
        }

        private static void DescribedEffort()
        {
            Func<RuntimeAccess, string, string, Dispatch.Plan> describe = (access, model, effort) =>
                Dispatch.Describe(access, model, null, @"C:\work", "windows", "Test-1", null, effort);
            Func<Dispatch.Plan, int, string> tail = (plan, count) => string.Join(" ", plan.Arguments.Skip(plan.Arguments.Count - count));

            var claude = describe(PlanAgent("claude", "claude"), "sonnet", "high");
            Assert(claude.Supported && claude.Effort == "high" && tail(claude, 4) == "--model sonnet --effort high", "Claude Code: " + claude.Reason + " " + string.Join(" ", claude.Arguments));
            Assert(!claude.SignIn.Arguments.Contains("--effort"), "The sign-in check got the task's effort.");
            var codex = describe(Codex(), "gpt-a", "medium");
            Assert(codex.Supported && tail(codex, 4) == "-m gpt-a -c model_reasoning_effort=\"medium\"", "Codex: " + codex.Reason + " " + string.Join(" ", codex.Arguments));
            var pi = describe(Pi(), "mapped", "max");
            Assert(pi.Supported && tail(pi, 4) == "--model mapped --thinking max", "Pi: " + pi.Reason + " " + string.Join(" ", pi.Arguments));
            var agy = describe(PlanAgent("antigravity", "antigravity"), "gemini-4-neon-high", "high");
            Assert(agy.Supported && agy.Effort == "high" && tail(agy, 2) == "--model gemini-4-neon-high", "Antigravity refuses --effort beside an id that names one: " + string.Join(" ", agy.Arguments));

            var plain = describe(PlanAgent("claude", "claude"), "sonnet", null);
            Assert(plain.Supported && plain.Effort == null && tail(plain, 2) == "--model sonnet", "Without an effort the agent's own default must stand.");

            Assert(describe(Codex(), "gpt-a", "high").Reason == "this model's effort through Codex can be low, medium", "Codex got a level the model does not take: " + describe(Codex(), "gpt-a", "high").Reason);
            Assert(!describe(Codex(), "gpt-a", "ultra").Supported, "ultra was passed to Codex.");
            Assert(!describe(PlanAgent("claude", "claude"), "sonnet", "minimal").Supported, "Claude Code replaces \"minimal\" by its default without a word.");
            Assert(!describe(PlanAgent("antigravity", "antigravity"), "gemini-4-neon-high", "low").Supported, "An effort the model id contradicts was accepted.");
            Assert(describe(Pi(), "answers", "high").Reason.Contains("no choice of effort"), "Pi ignores an effort for a model that does not reason.");

            // The managed copy offers another shell's arguments, which must carry the effort too.
            var managed = Pi();
            managed.Where = "windows";
            managed.Distro = null;
            managed.Managed = true;
            managed.Program = @"C:\copy\pi.exe";
            managed.ConfigFolder = @"C:\copy\config";
            managed.Shells = new[] { "git_bash" };
            var both = Dispatch.Describe(managed, "thinks", Dispatch.Modify, @"C:\work", "windows", null, null, "low");
            Assert(both.Supported && tail(both, 2) == "--thinking low" && string.Join(" ", both.Alternatives["git_bash"]).EndsWith("--model thinks --thinking low", StringComparison.Ordinal),
                "The managed copy's shells do not agree on the effort: " + both.Reason);
        }

        private static Dictionary<string, object> Call(McpServer server, string tool, string arguments)
        {
            var reply = Json.Parse(server.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool + "\",\"arguments\":" + arguments + "}}"));
            return Json.Obj(Json.Obj(reply, "result"), "structuredContent");
        }

        private static void EffortTools()
        {
            NetworkBackoff.Clear();
            var now = DateTime.Now;
            Func<string, FreeModel> free = id => new FreeModel { Id = id, Name = id, Context = 262144, MaxOutput = 32768, Tools = true, Free = FreeStatus.ZeroPrice };
            var snap = new Snapshot();
            snap.Providers.Add(new ProviderState { Id = "openrouter", Name = "OpenRouter",
                Catalogue = new Catalogue { ReadAt = now, Pool = "openrouter:free", Models = new List<FreeModel> { free("thinks"), free("answers") } } });
            var scan = new RuntimeScan();
            scan.Found.Add(new RuntimePlace { Runtime = "pi", Where = "wsl", Distro = "Test-1" });
            scan.Access.Add(Pi());
            var server = new McpServer(() => snap, () => false, null, null, () => scan);

            var candidates = ((IList)Call(server, "list_candidates", "{\"tools\":true}")["candidates"]).OfType<Dictionary<string, object>>().ToDictionary(c => Json.Str(c, "model"));
            Assert(Join(((IList)candidates["thinks"]["efforts"]).Cast<string>()) == "minimal,low,medium,high", "A candidate's efforts are missing or wrong.");
            Assert(!candidates["answers"].ContainsKey("efforts"), "A model without a choice of effort lists some.");

            const string describe = "{\"service\":\"openrouter\",\"model\":\"thinks\",\"runtime\":\"pi\",\"effort\":\"";
            var described = Call(server, "describe_dispatch", describe + "low\"}");
            Assert(Json.Bool(described, "supported") && Json.Str(described, "effort") == "low" && ((IList)described["arguments"]).Cast<string>().Contains("--thinking"), "describe_dispatch dropped the effort.");
            var refused = Call(server, "describe_dispatch", describe + "max\"}");
            Assert(!Json.Bool(refused, "supported") && Json.Str(refused, "reason").Contains("minimal, low, medium, high"), "A level Pi would clamp was described.");
        }

        private static void UnusableDefinition()
        {
            Func<string, DispatchEffort> read = json => DispatchEffort.FromJson(Json.Parse(json));
            Assert(read("{ \"arguments\": [\"--effort\", \"{effort}\"], \"levels\": [\"high\", \"low\", \"turbo\"] }").Levels.SequenceEqual(new[] { "low", "high" }), "Levels must be the known ones, weakest first.");
            Assert(read("{ \"arguments\": [\"--effort\", \"high\"], \"levels\": [\"high\"] }") == null, "An option that ignores the level was accepted.");
            Assert(read("{ \"arguments\": [\"{effort}\"], \"levels\": [\"turbo\"] }") == null && read("{ \"arguments\": [\"{effort}\"] }") == null && DispatchEffort.FromJson(null) == null, "An option without a known level was accepted.");
        }
    }
}
