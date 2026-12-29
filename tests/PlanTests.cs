using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AIMeter
{
    /// <summary>
    /// Delegation on subscription plans (ADR 0003): when a plan is offered, why it is not, where it stands against free
    /// models, and how describe_dispatch and claim_capacity describe and guard a plan agent.
    /// </summary>
    internal static class PlanTests
    {
        internal static void Register(Action<string, Action> test)
        {
            test("A plan is offered only when asked for, allowed in Settings and not the coordinator's own", PolicyGate);
            test("A plan needs a fresh reading of a plan sign-in, no paid usage beyond it and room above the reserve", PlanRoomRules);
            test("Free models come first, then a plan whose room is about to be lost, in the plan's model order", PlanOrder);
            test("Codex's own model list gives the ChatGPT plan's models in its order", CodexModelList);
            test("list_candidates reports a plan candidate with its windows, reserve and reason", PlanCandidateTool);
            test("describe_dispatch starts a plan agent from a clean environment, with a sign-in check", PlanDispatch);
            test("claim_capacity checks the plan again and names the windows it draws on", PlanClaim);
            test("A plan model must meet the task's context and reply size, and unknown limits fail a stated need", PlanNeeds);
            test("A dispatch refuses a model, workspace or distribution that could become an option or break a line, for every agent", UnsafeValues);
            test("Antigravity CLI on a Google AI plan draws only on its model's quota group, after local and free models", AntigravityPlan);
            test("A plan agent's own overage setting is read from its home, and anything unreadable says nothing", OverageSetting);
            test("list_candidates always says how every plan stands, and seeing one never makes it a candidate", PlanStates);
            test("A plan's state gives the reason that keeps every model from it, and until when", PlanStateReasons);
            test("get_limits names each plan window as a lease does, with the models it covers", WindowNames);
            test("A plan is offered only where its agent is signed in to the account that was read", PlanAccounts);
            test("A plan agent's account is read from its home, and a sign-in that names none says nothing", AccountsInHomes);
            test("A coordinator is known by its service or agent, and a name AI Meter does not know excludes every plan", Coordinators);
        }

        private static void OverageSetting()
        {
            string home = Path.Combine(Settings.Folder, "agy-home-" + Guid.NewGuid().ToString("N"));
            string file = Path.Combine(home, @".gemini\antigravity-cli\settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            var plan = Agents.Get("antigravity").Plan;
            Assert(!plan.OverageOn(home), "A missing settings file turned the warning on.");
            Action<string> write = text => File.WriteAllText(file, text, new UTF8Encoding(false));
            write("{ \"model\": \"x\", \"useG1Credits\": true }");
            Assert(plan.OverageOn(home), "useG1Credits on was not seen.");
            write("{ \"useG1Credits\": false }");
            Assert(!plan.OverageOn(home), "useG1Credits off was read as on.");
            write("{ \"useG1Credits\": tru");
            Assert(!plan.OverageOn(home), "A broken settings file turned the warning on.");
            Assert(!Agents.Get("claude").Plan.OverageOn(home), "An agent that declares no such setting got one.");
            var outside = RuntimeKind.FromJson("{ \"id\": \"other\", \"plan\": { \"service\": \"s\", \"sign_in\": { \"arguments\": [\"a\"], \"text\": \"t\" }, " +
                "\"overage_setting\": { \"file\": \"../elsewhere.json\", \"field\": \"f\" } } }", "test");
            Assert(outside.Plan != null && outside.Plan.OverageFile == null, "A file outside the home was accepted.");
        }

        private static void WindowNames()
        {
            var now = DateTime.Now;
            var snap = Fixture(now);
            var claude = snap.Providers.First(p => p.Id == "claude").Usage;
            claude.Windows.Add(new UsageWindow { Label = "Week", Suffix = "Opus", Short = "m", Used = 90, ResetsAt = now.AddDays(2), StartedAt = now.AddDays(-5) });
            claude.Windows.Add(new UsageWindow { Label = "Month", Short = UsageWindow.ShortMonth, Used = 5 });
            var gemini = AntigravityProvider.Parse(QuotaSummary(now));
            snap.Providers.Add(new ProviderState { Id = "antigravity", Name = "Antigravity", Usage = gemini });
            var server = new McpServer(() => snap, () => false);
            Func<string, List<string>> names = service => ((IList)((IList)Call(server, "get_limits", "{\"service\":\"" + service + "\"}")["services"]).OfType<Dictionary<string, object>>()
                .Single()["limits"]).OfType<Dictionary<string, object>>().Select(l => (Json.Str(l, "window") ?? "-") + "/" + (Json.Str(l, "models") ?? "all")).ToList();
            Assert(names("claude").SequenceEqual(new[] { "5h/all", "7d/all", "7d/Opus", "-/all" }), "Claude's windows are named wrongly: " + string.Join(", ", names("claude")));
            // The first weekly window belongs to the other group: only its models tell a Gemini task's window apart.
            Assert(names("antigravity").SequenceEqual(new[] { "5h/Gemini", "7d/Claude + GPT", "7d/Gemini" }), "Antigravity's windows do not name their group: " + string.Join(", ", names("antigravity")));
        }

        /// <summary>loadCodeAssist as recorded for a Google AI Pro account, without its email and notices.</summary>
        private const string ProLoad = "{ \"currentTier\": { \"id\": \"free-tier\", \"name\": \"Antigravity\" }, \"cloudaicompanionProject\": \"aicode-consumers\", " +
            "\"gcpManaged\": false, \"paidTier\": { \"id\": \"g1-pro-tier\", \"name\": \"Google AI Pro\", " +
            "\"availableCredits\": [ { \"creditType\": \"GOOGLE_ONE_AI\", \"minimumCreditAmountForUsage\": \"50\" } ] }, \"isWorkspaceUser\": false }";

        /// <summary>
        /// retrieveUserQuotaSummary in its recorded shape: the "Claude and GPT models" group first, its weekly limit used
        /// up and its 5-hour one disabled, then "Gemini Models" with room and a 5-hour window resetting in 40 minutes.
        /// </summary>
        private static Dictionary<string, object> QuotaSummary(DateTime now)
        {
            Func<TimeSpan, string> at = t => now.ToUniversalTime().Add(t).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
            return Json.Parse("{ \"groups\": [ " +
                "{ \"displayName\": \"Claude and GPT models\", \"buckets\": [ " +
                "{ \"bucketId\": \"3p-weekly\", \"window\": \"weekly\", \"resetTime\": \"" + at(TimeSpan.FromHours(18)) + "\", \"remainingFraction\": 0 }, " +
                "{ \"bucketId\": \"3p-5h\", \"window\": \"5h\", \"disabled\": true, \"remainingFraction\": 1 } ] }, " +
                "{ \"displayName\": \"Gemini Models\", \"buckets\": [ " +
                "{ \"bucketId\": \"gemini-weekly\", \"window\": \"weekly\", \"resetTime\": \"" + at(TimeSpan.FromDays(3)) + "\", \"remainingFraction\": 0.9149737 }, " +
                "{ \"bucketId\": \"gemini-5h\", \"window\": \"5h\", \"resetTime\": \"" + at(TimeSpan.FromMinutes(40)) + "\", \"remainingFraction\": 0.8221337 } ] } ] }");
        }

        private static void AntigravityPlan()
        {
            NetworkBackoff.Clear();
            var now = DateTime.Now;
            Func<string, Usage> reading = load =>
            {
                var u = AntigravityProvider.Parse(QuotaSummary(now));
                u.SignIn = AntigravityProvider.SignInOf(Json.Parse(load));
                u.PlanAccount = Account;
                u.At = now.AddMinutes(-2);
                return u;
            };
            Func<Usage, Snapshot> snapshot = u =>
            {
                var snap = Fixture(now);
                snap.Providers.Add(new ProviderState { Id = "antigravity", Name = "Antigravity", Usage = u });
                snap.Providers.Add(new ProviderState { Id = "local", Name = "Local models", Models = new List<LocalModel>(),
                    LocalOffers = new List<LocalOffer> { new LocalOffer { Port = 8800, Where = "WSL", Server = "llama-swap", Model = "qwen4", Text = true, Context = 524288 } } });
                return snap;
            };
            var scan = Scan();
            var agy = Candidates.PlanAccess("antigravity", "antigravity", "wsl", "Test-1");
            agy.Program = "/home/me/.local/bin/agy";
            agy.Home = "/home/me";
            agy.PlanAccount = Account;
            scan.Access.Add(agy);
            var local = Candidates.Access("qwen4-locale", "pi", "wsl", "local\npi\n/home/me");
            local.Local = true;
            local.Provider = "qwen4-locale";
            local.Distro = "Test-1";
            local.ModelsFile = Path.Combine(Settings.Folder, "pi-local-" + Guid.NewGuid().ToString("N") + ".json");
            local.ModelsFormat = "pi-custom";
            File.WriteAllText(local.ModelsFile, "{ \"providers\": { \"qwen4-locale\": { \"baseUrl\": \"http://127.0.0.1:8800/v1\", \"apiKey\": \"none\", " +
                "\"models\": [ { \"id\": \"qwen4\", \"contextWindow\": 524288, \"maxTokens\": 32768 } ] } } }", new UTF8Encoding(false));
            scan.Access.Add(local);
            var asking = Asking("openai", "claude", "antigravity");

            var pro = reading(ProLoad);
            Assert(pro.SignIn == "google_ai" && pro.QuotaGroups, "A Google AI Pro reading through Antigravity CLI's sign-in did not confirm the plan.");
            var s = Candidates.Select(snapshot(pro), scan, asking, now);
            var gemini = new[] { "gemini-4-neon-high", "gemini-4-carbon-high", "gemini-4-hydrogen-medium", "gemini-4-hydrogen-low" };
            Assert(Order(s).SequenceEqual(new[] { "qwen4-locale/qwen4@pi", "openrouter/z/large:free@pi" }.Concat(gemini.Select(m => "antigravity/" + m + "@antigravity"))
                .Concat(new[] { "claude/sonnet@claude", "claude/opus@claude", "claude/fable@claude", "claude/haiku@claude" })),
                "The order must be local, free, the expiring Gemini group, then the other plans: " + string.Join(", ", Order(s)));
            var first = s.Chosen.First(c => c.Provider.Id == "antigravity");
            Assert(Candidates.BillingOf(first) == "included_in_plan" && first.Pool == "antigravity:plan" && first.Plan.Expiring, "A Gemini plan candidate lacks its billing, pool or expiry.");
            Assert(first.Plan.Windows.Count == 2 && first.Plan.Windows.All(w => w.Model == "Gemini") && first.Plan.Binding.Name == "5h Gemini",
                "A Gemini model drew on another group's windows: " + string.Join(", ", first.Plan.Windows.Select(w => w.Name)));

            // The used-up "Claude + GPT" group binds its own models only; a model no group covers has no known room.
            PlanRoom plan;
            var claudeRoom = Candidates.PlanRoomOf(snapshot(pro).Providers.First(p => p.Id == "antigravity"), agy, "claude-sonnet-5-5", null, now, null, out plan);
            Assert(claudeRoom.Blocking == "plan_reserve" && plan.Windows.Single().Name == "7d Claude + GPT", "The used-up Claude + GPT group did not block its own models.");
            Assert(Candidates.PlanRoomOf(snapshot(pro).Providers.First(p => p.Id == "antigravity"), agy, "argon-1", null, now, null, out plan).Blocking == "plan_usage_unknown",
                "A model in no quota group was given room.");

            // The free tier has no paidTier: its quotas cost nothing, so it is offered with the same consent and reserves.
            const string FreeLoad = "{ \"currentTier\": { \"id\": \"free-tier\" }, \"gcpManaged\": false }";
            var free = Candidates.Select(snapshot(reading(FreeLoad)), scan, asking, now);
            Assert(gemini.All(m => free.Chosen.Any(c => c.Provider.Id == "antigravity" && c.Model.Id == m)), "A free-tier Google sign-in was refused.");

            // A setting that lets the user's own agy sessions spend AI credits is a warning, never a reason to leave the plan out.
            Assert(Dispatch.Warnings(agy).Count == 0, "A plan agent without the setting got a warning.");
            agy.PlanOverageOn = true;
            Assert(Candidates.Select(snapshot(pro), scan, asking, now).Chosen.Any(c => c.Access == agy), "Overage on in the agent's own settings excluded the plan.");
            var described = Dispatch.Describe(agy, gemini[0], null, @"C:\work", "windows", "Test-1", "1.6.1");
            Assert(described.Supported && described.Warnings.SequenceEqual(new[] { "plan_overage_on_in_agent" }) && described.Notes.Any(n => n.Contains("useG1Credits")) &&
                described.Arguments.Any(a => a.Contains("\"useG1Credits\":false")), "The overage warning, its note or the override that turns it off is missing.");
            agy.PlanOverageOn = false;

            // Without a confirmed consumer account (no answer, another tier, Cloud, Workspace, a project of one's own), no Gemini model is offered.
            var unconfirmed = new[]
            {
                "{}",
                FreeLoad.Replace("\"gcpManaged\": false", "\"gcpManaged\": true"),
                FreeLoad.Replace("\"gcpManaged\": false", "\"isWorkspaceUser\": true"),
                FreeLoad.Replace("free-tier", "legacy-tier"),
                "{ \"currentTier\": { \"id\": \"free-tier\" }, \"paidTier\": { \"id\": \"standard-tier\" } }",
                ProLoad.Replace("\"gcpManaged\": false", "\"gcpManaged\": true"),
                ProLoad.Replace("\"isWorkspaceUser\": false", "\"isWorkspaceUser\": true"),
                "{ \"paidTier\": { \"id\": \"standard-tier\", \"usesGcpTos\": true, \"userDefinedCloudaicompanionProject\": true } }",
            };
            // A unified sign-in is asked about its consumer track whatever the CLI is on: only the sign-in says which.
            Func<string, bool> consumer = document => AntigravityProvider.NamesConsumer(Json.Parse(document));
            Assert(consumer("{ \"unified\": true, \"auth_method\": \"consumer\" }"), "A unified consumer sign-in did not confirm the plan.");
            Assert(!consumer("{ \"unified\": true, \"auth_method\": \"business\" }") && !consumer("{ \"unified\": true }"), "A unified sign-in that may be a business one confirmed the plan.");
            Assert(consumer("{ \"token\": { \"access_token\": \"t\" } }"), "An earlier sign-in, asked about without a track, no longer confirms the plan.");
            foreach (var load in unconfirmed)
            {
                var refused = Candidates.Select(snapshot(reading(load)), scan, asking, now);
                Assert(gemini.All(m => ReasonFor(refused, "antigravity", m) == "plan_sign_in_not_confirmed") && !refused.Chosen.Any(c => c.Provider.Id == "antigravity"),
                    "An unconfirmed sign-in offered the Antigravity plan: " + load);
            }
        }

        private static void PlanNeeds()
        {
            NetworkBackoff.Clear();
            var now = DateTime.Now;
            Func<long, long, Selection> asking = (context, output) => Candidates.Select(Fixture(now), Scan(),
                new Requirements { Tools = true, Plan = true, Coordinator = "other", PlansAllowed = new[] { "claude", "openai" }, MinContext = context, MinOutput = output }, now);

            var big = asking(300000, 0);
            Assert(ReasonFor(big, "claude", "sonnet") == null && ReasonFor(big, "claude", "opus") == "context_unknown",
                "Claude Code's sonnet states its context and opus does not: " + ReasonFor(big, "claude", "opus"));
            Assert(ReasonFor(big, "openai", "gpt-a") == null && ReasonFor(big, "openai", "gpt-b") == "context_too_small", "Codex's cached context windows were not applied.");
            var reply = asking(0, 20000);
            Assert(ReasonFor(reply, "claude", "sonnet") == null && ReasonFor(reply, "claude", "haiku") == "output_unknown" && ReasonFor(reply, "openai", "gpt-a") == "output_unknown",
                "A stated reply size was not required of plan models.");
            Assert(Order(asking(0, 0)).Count(c => c.StartsWith("claude/", StringComparison.Ordinal)) == 4, "Without needs every plan model must stay a candidate.");
        }

        private static void UnsafeValues()
        {
            var pi = Candidates.Access("openrouter", "pi", "wsl", "key-openrouter-0123456789");
            pi.Distro = "Test-1";
            pi.Program = "/home/me/.npm-global/bin/pi";
            pi.Provider = "openrouter";
            var claude = Scan().Access.Single(a => a.Runtime == "claude");
            foreach (var access in new[] { pi, claude })
            {
                Func<string, string, string, string> refusal = (model, workspace, distro) =>
                {
                    var plan = Dispatch.Describe(access, model, null, workspace, "windows", distro, null);
                    return plan.Supported ? null : plan.Reason;
                };
                Assert(refusal("a/model:free", @"C:\work", "Test-1") == null, access.Runtime + ": an ordinary model and folder were refused.");
                Assert(refusal("--dangerously-skip-permissions", @"C:\work", "Test-1").Contains("model starts with \"-\""), access.Runtime + ": a model id that is an option was described.");
                Assert(refusal("a/model\n--yolo", @"C:\work", "Test-1").Contains("model contains a control character"), access.Runtime + ": a model id with a newline was described.");
                Assert(refusal("a/model", "-C/etc", "Test-1").Contains("workspace starts with"), access.Runtime + ": a workspace that is an option was described.");
                Assert(refusal("a/model", "C:\\work\u0000x", "Test-1").Contains("workspace contains a control character"), access.Runtime + ": a workspace with NUL was described.");
                Assert(refusal("a/model", @"C:\work", "-e").Contains("distribution starts with"), access.Runtime + ": a distribution that is an option was described.");
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        /// <summary>The account every fixture reads and every plan agent is signed in to, unless a test says otherwise.</summary>
        private const string Account = "one account";

        /// <summary>A plan's usage: the 5-hour and weekly windows with the share used and their resets.</summary>
        private static Usage PlanUsage(string signIn, double fiveHoursUsed, double weekUsed, DateTime now, TimeSpan? fiveHoursLeft = null, TimeSpan? weekLeft = null)
        {
            var u = new Usage { Source = "live", At = now.AddMinutes(-2), SignIn = signIn, PlanAccount = Account };
            u.Windows.Add(new UsageWindow { Label = "Session 5 h", Short = UsageWindow.ShortFiveHours, Used = fiveHoursUsed, ResetsAt = now.Add(fiveHoursLeft ?? TimeSpan.FromHours(3)) });
            u.Windows.Add(new UsageWindow { Label = "Week", Short = UsageWindow.ShortWeek, Used = weekUsed, ResetsAt = now.Add(weekLeft ?? TimeSpan.FromDays(4)) });
            return u;
        }

        /// <summary>Claude and ChatGPT plans with room, and OpenRouter's one free model.</summary>
        private static Snapshot Fixture(DateTime now, Usage claude = null, Usage openai = null)
        {
            var snap = new Snapshot();
            snap.Providers.Add(new ProviderState { Id = "claude", Name = "Claude", Usage = claude ?? PlanUsage("plan", 20, 30, now) });
            snap.Providers.Add(new ProviderState { Id = "openai", Name = "ChatGPT", Usage = openai ?? PlanUsage("chatgpt", 10, 10, now) });
            var router = new Catalogue { ReadAt = now, Pool = "openrouter:free", Models = new List<FreeModel>
                { new FreeModel { Id = "z/large:free", Name = "Large", Context = 262144, MaxOutput = 32768, Tools = true, Free = FreeStatus.ZeroPrice } } };
            snap.Providers.Add(new ProviderState { Id = "openrouter", Name = "OpenRouter", Catalogue = router });
            return snap;
        }

        /// <summary>Claude Code (native) and Codex (npm) in WSL on their plans, and Pi with an OpenRouter key.</summary>
        private static RuntimeScan Scan()
        {
            var scan = new RuntimeScan();
            scan.Found.Add(new RuntimePlace { Runtime = "claude", Where = "wsl", Distro = "Test-1" });
            scan.Found.Add(new RuntimePlace { Runtime = "codex", Where = "wsl", Distro = "Test-1" });
            scan.Found.Add(new RuntimePlace { Runtime = "pi", Where = "wsl", Distro = "Test-1" });
            var claude = Candidates.PlanAccess("claude", "claude", "wsl", "Test-1");
            claude.Program = "/home/me/.local/bin/claude";
            claude.Home = "/home/me";
            claude.PlanAccount = Account;
            scan.Access.Add(claude);
            var codex = Candidates.PlanAccess("openai", "codex", "wsl", "Test-1");
            codex.Program = "/home/me/.npm-global/bin/codex";
            codex.Home = "/home/me";
            codex.PlanAccount = Account;
            codex.NeedsNode = true;
            codex.NodeFolder = "/usr/bin";
            codex.ModelsFile = CodexModels();
            codex.ModelsFormat = "codex";
            scan.Access.Add(codex);
            var pi = Candidates.Access("openrouter", "pi", "wsl", "key-openrouter-0123456789");
            pi.Distro = "Test-1";
            pi.Program = "/home/me/.npm-global/bin/pi";
            scan.Access.Add(pi);
            return scan;
        }

        private static string codexModels;

        /// <summary>A Codex model cache: two models for people to pick, in priority order, and a hidden one.</summary>
        private static string CodexModels()
        {
            if (codexModels != null) return codexModels;
            codexModels = Path.Combine(Settings.Folder, "codex-models-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(codexModels, "{ \"identity\": \"not read\", \"models\": [" +
                "{ \"slug\": \"gpt-b\", \"display_name\": \"GPT-B\", \"visibility\": \"list\", \"priority\": 2, \"context_window\": 200000 }," +
                "{ \"slug\": \"gpt-hidden\", \"visibility\": \"hide\", \"priority\": 0 }," +
                "{ \"slug\": \"gpt-a\", \"display_name\": \"GPT-A\", \"visibility\": \"list\", \"priority\": 1, \"context_window\": 400000 } ] }", new UTF8Encoding(false));
            return codexModels;
        }

        private static Requirements Asking(string coordinator, params string[] allowed)
        {
            return new Requirements { Tools = true, Plan = true, Coordinator = coordinator, PlansAllowed = allowed };
        }

        private static List<string> Order(Selection s) { return s.Chosen.Select(c => c.Provider.Id + "/" + c.Model.Id + "@" + c.Access.Runtime).ToList(); }

        private static string ReasonFor(Selection s, string service, string model)
        {
            var e = s.Excluded.FirstOrDefault(x => x.Service == service && x.Models.Contains(model));
            return e == null ? null : e.Reason;
        }

        private static void PolicyGate()
        {
            NetworkBackoff.Clear();
            var now = DateTime.Now;
            var plain = Candidates.Select(Fixture(now), Scan(), new Requirements { Tools = true }, now);
            Assert(Order(plain).SequenceEqual(new[] { "openrouter/z/large:free@pi" }), "A plan was offered without include_plan: " + string.Join(", ", Order(plain)));
            Assert(ReasonFor(plain, "claude", "sonnet") == "plan_not_requested" && ReasonFor(plain, "openai", "gpt-a") == "plan_not_requested", "Plans not asked for were not reported as such.");

            var off = Candidates.Select(Fixture(now), Scan(), Asking("openai"), now);
            Assert(ReasonFor(off, "claude", "sonnet") == "plan_off_in_settings", "A plan the user did not allow was not excluded for it.");
            var noCoordinator = Candidates.Select(Fixture(now), Scan(), Asking(null, "claude", "openai"), now);
            Assert(ReasonFor(noCoordinator, "claude", "opus") == "coordinator_unknown" && ReasonFor(noCoordinator, "openai", "gpt-a") == "coordinator_unknown",
                "Without a coordinator every plan must be excluded.");

            var fromClaude = Candidates.Select(Fixture(now), Scan(), Asking("claude", "claude", "openai"), now);
            Assert(ReasonFor(fromClaude, "claude", "sonnet") == "same_plan_as_coordinator", "The coordinator's own plan was offered.");
            Assert(Order(fromClaude).SequenceEqual(new[] { "openrouter/z/large:free@pi", "openai/gpt-a@codex", "openai/gpt-b@codex" }),
                "A coordinator in Claude Code must get Codex on the ChatGPT plan after free models: " + string.Join(", ", Order(fromClaude)));
            var fromCodex = Candidates.Select(Fixture(now), Scan(), Asking("openai", "claude", "openai"), now);
            Assert(ReasonFor(fromCodex, "openai", "gpt-a") == "same_plan_as_coordinator" &&
                Order(fromCodex).Skip(1).SequenceEqual(new[] { "claude/sonnet@claude", "claude/opus@claude", "claude/fable@claude", "claude/haiku@claude" }),
                "A coordinator in Codex must get Claude Code's models in the plan's order: " + string.Join(", ", Order(fromCodex)));
            Assert(ReasonFor(Candidates.Select(Fixture(now), Scan(), Asking("Codex", "claude", "openai"), now), "openai", "gpt-a") == "same_plan_as_coordinator",
                "A coordinator that named its agent, not its service, was offered its own plan.");
            Assert(ReasonFor(Candidates.Select(Fixture(now), Scan(), Asking("pi", "claude", "openai"), now), "openai", "gpt-a") != "same_plan_as_coordinator",
                "An agent without a plan was taken for a coordinator on one.");
            var claudeOnly = Candidates.Select(Fixture(now), Scan(), new Requirements { Tools = true, Plan = true, Coordinator = "openai", PlansAllowed = new[] { "claude" }, Service = "claude" }, now);
            Assert(claudeOnly.Chosen.All(c => c.Provider.Id == "claude") && claudeOnly.Chosen.Count == 4, "service did not narrow the plans.");
        }

        private static void PlanRoomRules()
        {
            NetworkBackoff.Clear();
            var now = DateTime.Now;
            Func<Usage, string> reason = u => ReasonFor(Candidates.Select(Fixture(now, u), Scan(), Asking("openai", "claude"), now), "claude", "sonnet");

            var stale = PlanUsage("plan", 10, 10, now);
            stale.At = now.AddMinutes(-16);
            Assert(reason(stale) == "plan_usage_unknown", "A reading older than 15 minutes was trusted.");
            Assert(ReasonFor(Candidates.Select(Fixture(now), Scan(), Asking("openai", "claude"), now), "claude", "sonnet") == null, "A fresh reading was not trusted.");
            var snapNone = Fixture(now);
            snapNone.Providers.First(p => p.Id == "claude").Usage = null;
            Assert(ReasonFor(Candidates.Select(snapNone, Scan(), Asking("openai", "claude"), now), "claude", "sonnet") == "plan_usage_unknown", "A plan without a reading was offered.");

            var appCache = PlanUsage(null, 10, 10, now);   // The Claude app's cache: no word on the sign-in or extra usage.
            Assert(reason(appCache) == "plan_sign_in_not_confirmed", "A reading that does not show a plan sign-in was trusted.");
            var apiKey = PlanUsage("apikey", 10, 10, now);
            Assert(ReasonFor(Candidates.Select(Fixture(now, null, apiKey), Scan(), Asking("claude", "openai"), now), "openai", "gpt-a") == "plan_sign_in_not_confirmed",
                "Codex signed in with an API key was offered.");

            var extra = PlanUsage("plan", 10, 10, now);
            extra.ExtraActive = true;
            Assert(reason(extra) == "plan_extra_usage_on", "Claude with extra usage on was offered.");
            var credits = PlanUsage("chatgpt", 10, 10, now);
            credits.CreditsAvailable = true;
            Assert(ReasonFor(Candidates.Select(Fixture(now, null, credits), Scan(), Asking("claude", "openai"), now), "openai", "gpt-b") == "plan_credits_on",
                "Codex with credits it would spend past the plan was offered.");

            // Default reserves: 40% of the 5-hour window, 25% of the weekly one; the plan reopens when the window resets.
            var low = PlanUsage("plan", 61, 10, now);
            var lowSelection = Candidates.Select(Fixture(now, low), Scan(), Asking("openai", "claude"), now);
            var lowExclusion = lowSelection.Excluded.Single(e => e.Service == "claude");
            Assert(lowExclusion.Reason == "plan_reserve" && lowExclusion.Until == low.Windows[0].ResetsAt && lowExclusion.Models.Count == 4, "The 5-hour reserve did not exclude the plan until its reset.");
            Assert(reason(PlanUsage("plan", 59, 74, now)) == null, "Room above both reserves was refused.");
            Assert(reason(PlanUsage("plan", 10, 76, now)) == "plan_reserve", "The weekly reserve was not kept.");
            var custom = Candidates.Select(Fixture(now, PlanUsage("plan", 61, 10, now)), Scan(),
                new Requirements { Tools = true, Plan = true, Coordinator = "openai", PlansAllowed = new[] { "claude" }, Reserves = new Dictionary<string, int> { { "claude|5h", 30 } } }, now);
            Assert(ReasonFor(custom, "claude", "sonnet") == null, "The user's own reserve was not used.");

            // A weekly window kept for Opus binds Opus only.
            var scoped = PlanUsage("plan", 10, 10, now);
            scoped.Windows.Add(new UsageWindow { Label = "Week", Suffix = "Opus", Short = "m", Used = 90, ResetsAt = now.AddDays(2), StartedAt = now.AddDays(-5) });
            var scopedSelection = Candidates.Select(Fixture(now, scoped), Scan(), Asking("openai", "claude"), now);
            Assert(ReasonFor(scopedSelection, "claude", "opus") == "plan_reserve" && ReasonFor(scopedSelection, "claude", "sonnet") == null, "A model's own window did not bind only that model.");

            PlanRoom plan;
            var claude = Scan().Access.Single(a => a.Runtime == "claude");
            var room = Candidates.PlanRoomOf(Fixture(now).Providers[0], claude, "sonnet", null, now, null, out plan);
            Assert(room.MaxNewJobs == 1 && plan.Binding.Name == "7d" && Math.Abs(room.Ratio.Value - (70 - 25) / 75.0) < 1e-9, "The binding window or the room above the reserve is wrong.");
            var book = new LeaseBook(null);
            book.Claim(Candidates.PlanPool("claude"), "claude", "sonnet", "claude", "test", 600, 1, now);
            Assert(Candidates.PlanRoomOf(Fixture(now).Providers[0], claude, "sonnet", null, now, book, out plan).Blocking == "leased", "A plan must take one task at a time.");
        }

        private static void PlanAccounts()
        {
            NetworkBackoff.Clear();
            var now = DateTime.Now;
            const string NotConfirmed = "plan_account_not_confirmed";
            Func<string, string, string> reason = (read, agent) =>
            {
                var usage = PlanUsage("plan", 10, 10, now);
                usage.PlanAccount = read;
                var scan = Scan();
                scan.Access.Single(a => a.Runtime == "claude").PlanAccount = agent;
                return ReasonFor(Candidates.Select(Fixture(now, usage), scan, Asking("openai", "claude"), now), "claude", "sonnet");
            };
            Assert(reason("a", "a") == null, "The account that was read was refused.");
            Assert(reason("a", "b") == NotConfirmed, "One account's room was offered to an agent signed in to another.");
            Assert(reason("a", null) == NotConfirmed && reason(null, "a") == NotConfirmed && reason(null, null) == NotConfirmed, "An unknown account passed for the one that was read.");

            // Signed in to two accounts in two places: only the place with the account that was read can take a task.
            var two = Scan();
            var other = Candidates.PlanAccess("claude", "claude", "wsl", "Test-2");
            other.Program = "/home/me/.local/bin/claude";
            other.PlanAccount = "another account";
            two.Access.Add(other);
            var offered = Candidates.Select(Fixture(now), two, Asking("openai", "claude"), now);
            Assert(offered.Chosen.Where(c => c.Provider.Id == "claude").All(c => c.Access.Distro == "Test-1") && offered.Chosen.Count(c => c.Provider.Id == "claude") == 4 &&
                ReasonFor(offered, "claude", "sonnet") == null, "Two places on two accounts were not told apart.");
            Assert(Candidates.PlanStates(Fixture(now), two, Asking("openai", "claude"), now, null).Single(p => p.Service == "claude").Reason == null, "A plan usable in one of two places was reported closed.");

            // The sign-in changed after the list was made: the claim, the last check before a task starts, refuses it.
            var scanned = Scan();
            scanned.Access.Single(a => a.Runtime == "codex").PlanAccount = "another account";
            WithPlansAllowed(() =>
            {
                var server = new McpServer(() => Fixture(now), () => false, null, null, () => scanned, new LeaseBook(null));
                var claim = Call(server, "claim_capacity", "{\"service\":\"openai\",\"model\":\"gpt-a\",\"runtime\":\"codex\",\"coordinator\":\"claude\",\"client\":\"test\"}");
                Assert(Json.Bool(claim, "refused") && Json.Str(Json.Obj(Json.Obj(claim, "headroom"), "blocking"), "reason") == NotConfirmed, "A lease was given on another account: " + Json.Serialize(claim));
                var state = Plans(Call(server, "list_candidates", "{\"coordinator\":\"claude\"}")).Single(p => Json.Str(p, "service") == "openai");
                Assert(Json.Str(state, "status") == "unavailable" && Json.Str(state, "reason") == NotConfirmed, "The plan's state does not say its account is not confirmed.");
                Assert(!Json.Serialize(state).Contains("account\":") && !Json.Serialize(state).Contains(Account), "The account's key left AI Meter.");
            });

            var reading = PlanUsage("plan", 10, 10, now);
            Assert(reading.AsCache().PlanAccount == Account && reading.With(new UsageWindow[0]).PlanAccount == Account, "A copy of a reading lost its account.");
        }

        private static void AccountsInHomes()
        {
            Func<string> newHome = () => Path.Combine(Settings.Folder, "account-home-" + Guid.NewGuid().ToString("N"));
            Func<string, string, string> homeWith = (file, text) =>
            {
                string home = newHome(), path = Path.Combine(home, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, text, new UTF8Encoding(false));
                return home;
            };
            Action<string, string, string, string[], string[]> check = (service, file, signIn, others, unknown) =>
            {
                string key = Candidates.PlanAccountIn(service, homeWith(file, signIn));
                Assert(key != null && key == Candidates.PlanAccountIn(service, homeWith(file, signIn)), service + ": the same account in two homes was not recognised.");
                foreach (var text in others)
                {
                    string different = Candidates.PlanAccountIn(service, homeWith(file, text));
                    Assert(different != null && different != key, service + ": another account passed for the same one: " + text);
                }
                foreach (var text in unknown) Assert(Candidates.PlanAccountIn(service, homeWith(file, text)) == null, service + ": a sign-in that names no account got one: " + text);
                Assert(Candidates.PlanAccountIn(service, newHome()) == null, service + ": a home without a sign-in got an account.");
            };

            const string Claude = "{ \"claudeAiOauth\": { \"accessToken\": \"t\", \"accountUuid\": \"a1\", \"organizationUuid\": \"o1\" } }";
            const string ClaudeFile = @".claude\.credentials.json";
            check("claude", ClaudeFile, Claude, new[] { Claude.Replace("a1", "a2"), Claude.Replace("o1", "o2") },
                new[] { "{}", "{ \"claudeAiOauth\": { \"accessToken\": \"t\" } }", Claude.Replace("\"t\"", "\"\""), Claude.Substring(0, 60) });
            // An older CLI's sign-in names no account: the profile beside it does.
            string older = homeWith(ClaudeFile, "{ \"claudeAiOauth\": { \"accessToken\": \"t\" } }");
            File.WriteAllText(Path.Combine(older, ".claude.json"), "{ \"oauthAccount\": { \"accountUuid\": \"a1\", \"organizationUuid\": \"o1\" } }", new UTF8Encoding(false));
            Assert(Candidates.PlanAccountIn("claude", older) == Candidates.PlanAccountIn("claude", homeWith(ClaudeFile, Claude)), "The profile of an older sign-in was not read.");

            Func<string, string> token = email => "h." + Convert.ToBase64String(Encoding.UTF8.GetBytes("{ \"email\": \"" + email + "\" }")).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".s";
            Func<string, string, string> codex = (workspace, email) => "{ \"auth_mode\": \"chatgpt\", \"tokens\": { \"account_id\": \"" + workspace + "\", \"id_token\": \"" + token(email) + "\" } }";
            check("openai", @".codex\auth.json", codex("w1", "me@example.com"), new[] { codex("w2", "me@example.com"), codex("w1", "you@example.com") },
                new[] { "{ \"auth_mode\": \"apikey\", \"OPENAI_API_KEY\": \"k\", \"tokens\": null }", "{ \"tokens\": { \"account_id\": \"w1\", \"id_token\": \"broken\" } }" });
            Assert(Candidates.PlanAccountIn("openai", homeWith(@".codex\auth.json", codex("w1", "Me@Example.com"))) == Candidates.PlanAccountIn("openai", homeWith(@".codex\auth.json", codex("w1", "me@example.com"))),
                "The same email in another case was taken for another account.");

            const string Google = "{ \"token\": { \"access_token\": \"t\", \"refresh_token\": \"r1\" }, \"auth_method\": \"consumer\", \"id_token_email\": \"me@example.com\" }";
            const string GoogleFile = @".gemini\antigravity-cli\antigravity-oauth-token";
            check("antigravity", GoogleFile, Google, new[] { Google.Replace("me@", "you@"), "{ \"token\": { \"refresh_token\": \"r1\" } }" },
                new[] { "{ \"token\": { \"access_token\": \"t\" } }", Google.Replace("\"consumer\"", "\"business\", \"unified\": true") });
            Assert(Candidates.PlanAccountIn("antigravity", homeWith(GoogleFile, Google)) == AntigravityProvider.AccountOf(Json.Parse(Google.Replace("\"consumer\"", "\"consumer\", \"unified\": true"))),
                "The same consumer account under the CLI's two kinds of sign-in was not recognised.");

            Assert(Candidates.PlanAccountIn("someone-else", homeWith(ClaudeFile, Claude)) == null, "A service AI Meter cannot tell accounts of got one.");

            // The scan of an agent's home takes its account along.
            string installed = homeWith(ClaudeFile, Claude);
            Directory.CreateDirectory(Path.Combine(installed, @".local\bin"));
            File.WriteAllText(Path.Combine(installed, @".local\bin\claude"), "");
            var access = Candidates.Scan(null, new[] { new WslPlace { Distro = "Test-1", Home = installed } }, Candidates.Kinds, false).Access.Single(a => a.Plan);
            Assert(access.Runtime == "claude" && access.PlanAccount != null && access.PlanAccount == Candidates.PlanAccountIn("claude", installed), "The scan did not keep the agent's account.");
        }

        private static void Coordinators()
        {
            var names = new Dictionary<string, string>
            {
                { "claude", "claude" }, { " Claude Code ", "claude" }, { "codex", "openai" }, { "OpenAI", "openai" }, { "ChatGPT", "openai" }, { "antigravity\n", "antigravity" },
                { "Antigravity CLI", "antigravity" }, { "Amazon Bedrock", "aws-bedrock" }, { "pi", "other" }, { "Other", "other" },
            };
            foreach (var name in names) Assert(Candidates.CoordinatorService(name.Key) == name.Value, "The coordinator \"" + name.Key + "\" was taken for " + (Candidates.CoordinatorService(name.Key) ?? "nobody") + ".");
            foreach (var unknown in new[] { null, "", "  ", "nobody", "chat-gpt" }) Assert(Candidates.CoordinatorService(unknown) == null, "An unknown coordinator was accepted: " + unknown);

            NetworkBackoff.Clear();
            var now = DateTime.Now;
            Func<string, string> reason = coordinator => ReasonFor(Candidates.Select(Fixture(now), Scan(), Asking(coordinator, "claude", "openai"), now), "openai", "gpt-a");
            Assert(reason("nobody") == "coordinator_unknown" && reason(" ") == "coordinator_unknown", "A coordinator AI Meter does not know was offered a plan that may be its own.");
            Assert(reason("ChatGPT ") == "same_plan_as_coordinator" && reason("other") == null, "A coordinator's name was not matched to its plan.");
        }

        private static void PlanOrder()
        {
            NetworkBackoff.Clear();
            var now = DateTime.Now;
            // The 5-hour window resets in 40 minutes with room above its reserve: that room is about to be lost.
            var expiring = PlanUsage("plan", 20, 30, now, TimeSpan.FromMinutes(40));
            var s = Candidates.Select(Fixture(now, expiring), Scan(), Asking("openai", "claude"), now);
            int firstPlan = s.Chosen.FindIndex(c => c.Plan != null);
            Assert(Order(s).First() == "openrouter/z/large:free@pi" && firstPlan > 0 && s.Chosen.Skip(firstPlan).All(c => c.Plan != null) && Order(s)[firstPlan] == "claude/sonnet@claude",
                "Free models did not come before a plan about to lose its room, or the plan lost its model order: " + string.Join(", ", Order(s)));
            Assert(s.Chosen[firstPlan].Plan.Expiring && s.Chosen[firstPlan].Rank != null, "The candidate does not say its room is about to be lost.");

            var weekEnd = PlanUsage("plan", 20, 30, now, null, TimeSpan.FromHours(20));
            var weekEndSelection = Candidates.Select(Fixture(now, weekEnd), Scan(), Asking("openai", "claude"), now);
            Assert(Order(weekEndSelection).First() == "openrouter/z/large:free@pi" && weekEndSelection.Chosen.First(c => c.Plan != null).Plan.Expiring, "A week about to reset with room was not marked expiring after the free models.");
            var later = PlanUsage("plan", 20, 30, now, TimeSpan.FromMinutes(90), TimeSpan.FromHours(30));
            Assert(Order(Candidates.Select(Fixture(now, later), Scan(), Asking("openai", "claude"), now)).First() == "openrouter/z/large:free@pi", "A plan not about to reset came before free models.");
            var past = PlanUsage("plan", 20, 30, now, TimeSpan.FromMinutes(-5));
            Assert(Order(Candidates.Select(Fixture(now, past), Scan(), Asking("openai", "claude"), now)).First() == "openrouter/z/large:free@pi", "A reset already past counted as about to happen.");
        }

        private static void CodexModelList()
        {
            var access = Scan().Access.Single(a => a.Runtime == "codex");
            var models = Candidates.PlanModels(Agents.Get("codex"), access);
            Assert(models.Select(m => m.Id).SequenceEqual(new[] { "gpt-a", "gpt-b" }) && models[0].Name == "GPT-A" && models[0].Context == 400000,
                "Codex's models were not read in its priority order, without hidden ones.");
            Assert(AgentModels.Parse((Dictionary<string, object>)Json.Parse("{ \"nothing\": 1 }"), "codex") == null, "A file without models was read as a list.");
            var claude = Candidates.PlanModels(Agents.Get("claude"), null);
            Assert(claude.Select(m => m.Id).SequenceEqual(new[] { "sonnet", "opus", "fable", "haiku" }) && claude.All(m => m.Free.Status == "included_in_plan"),
                "Claude Code's plan models are wrong.");
        }

        private static Dictionary<string, object> Call(McpServer server, string tool, string arguments)
        {
            var reply = Json.Parse(server.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool + "\",\"arguments\":" + arguments + "}}"));
            return Json.Obj(Json.Obj(reply, "result"), "structuredContent");
        }

        /// <summary>Run with both plans allowed in Settings, then put the user's settings back.</summary>
        private static void WithPlansAllowed(Action action)
        {
            var plans = Settings.Current.DelegationPlans;
            var reserves = Settings.Current.DelegationReserves;
            try
            {
                Settings.Current.DelegationPlans = new Dictionary<string, bool> { { "claude", true }, { "openai", true } };
                Settings.Current.DelegationReserves = new Dictionary<string, int>();
                action();
            }
            finally
            {
                Settings.Current.DelegationPlans = plans;
                Settings.Current.DelegationReserves = reserves;
            }
        }

        private static void PlanCandidateTool()
        {
            NetworkBackoff.Clear();
            var now = DateTime.Now;
            var snap = Fixture(now);
            var scan = Scan();
            WithPlansAllowed(() =>
            {
                var server = new McpServer(() => snap, () => false, null, null, () => scan);
                var content = Call(server, "list_candidates", "{\"tools\":true,\"include_plan\":true,\"coordinator\":\"openai\"}");
                var candidates = ((IList)content["candidates"]).OfType<Dictionary<string, object>>().ToList();
                var first = candidates.First(c => Json.Str(c, "service") == "claude");
                var plan = Json.Obj(first, "plan");
                var windows = ((IList)plan["windows"]).OfType<Dictionary<string, object>>().ToList();
                Assert(Json.Str(first, "billing") == "included_in_plan" && Json.Str(first, "pool") == "claude:plan" && Json.Str(first, "model") == "sonnet",
                    "A plan candidate lacks its billing, pool or model.");
                Assert(windows.Count == 2 && Json.Str(windows[0], "window") == "5h" && Json.Num(windows[0], "remaining_percent") == 80 && Json.Num(windows[0], "reserve_percent") == 40,
                    "A plan candidate's windows are wrong.");
                Assert(Json.Str(plan, "binding_window") == "7d" && plan.ContainsKey("expiring") && Json.Str(Json.Obj(first, "rank"), "plan") == "fallback",
                    "A plan candidate does not say which window binds or where it stands.");
                Assert(Json.Str(Json.Obj(first, "rank"), "why").Contains("after free models"),
                    "A plan candidate's reason does not say it comes after free models.");
                var excluded = ((IList)content["excluded"]).OfType<Dictionary<string, object>>().ToList();
                Assert(excluded.Any(e => Json.Str(e, "service") == "openai" && Json.Str(e, "reason") == "same_plan_as_coordinator"), "The coordinator's own plan was not excluded through MCP.");
                Assert(((IList)content["pools"]).OfType<Dictionary<string, object>>().Any(p => Json.Str(p, "pool") == "claude:plan" && Json.Num(p, "max_new_jobs_now") == 1),
                    "The plan's pool is missing from pools.");
            });
        }

        private static List<Dictionary<string, object>> Plans(Dictionary<string, object> content) { return ((IList)content["plans"]).OfType<Dictionary<string, object>>().ToList(); }

        private static void PlanStates()
        {
            NetworkBackoff.Clear();
            var now = DateTime.Now;
            var snap = Fixture(now);
            var scan = Scan();
            var server = new McpServer(() => snap, () => false, null, null, () => scan);
            WithPlansAllowed(() =>
            {
                var content = Call(server, "list_candidates", "{\"tools\":true,\"coordinator\":\"openai\"}");
                Assert(((IList)content["candidates"]).OfType<Dictionary<string, object>>().All(c => Json.Str(c, "billing") == "free"), "A plan became a candidate without include_plan.");
                var plans = Plans(content).ToDictionary(p => Json.Str(p, "service"));
                Assert(plans.Keys.OrderBy(k => k).SequenceEqual(new[] { "claude", "openai" }), "Plans neither read nor set up must not be listed: " + string.Join(", ", plans.Keys));
                var claude = plans["claude"];
                var windows = ((IList)claude["windows"]).OfType<Dictionary<string, object>>().ToList();
                Assert(Json.Str(claude, "status") == "needs_agreement" && !claude.ContainsKey("reason") && Json.Str(claude, "runtime") == "claude" && ((IList)claude["places"]).Count == 1 &&
                    ((IList)claude["models"]).Cast<string>().First() == "sonnet" && Json.Str(claude, "read_at") != null, "A plan that only needs the user's agreement is reported wrongly: " + Json.Serialize(claude));
                Assert(windows.Count == 2 && Json.Str(windows[0], "window") == "5h" && Json.Num(windows[0], "remaining_percent") == 80 && Json.Num(windows[0], "reserve_percent") == 40 && Json.Str(windows[0], "resets_at") != null,
                    "The plan's windows are missing without include_plan.");
                Assert(Json.Str(plans["openai"], "status") == "unavailable" && Json.Str(plans["openai"], "reason") == "same_plan_as_coordinator" && ((IList)plans["openai"]["windows"]).Count == 2,
                    "The coordinator's own plan must show its room, though no task may use it.");
                Assert(Json.Str(Plans(Call(server, "list_candidates", "{\"include_plan\":true,\"coordinator\":\"openai\"}")).First(p => Json.Str(p, "service") == "claude"), "status") == "ready", "A requested plan with room is not ready.");
                Assert(Plans(Call(server, "list_candidates", "{\"service\":\"claude\"}")).Count == 1, "service did not narrow the plans.");
            });
            var notAllowed = Plans(Call(server, "list_candidates", "{\"coordinator\":\"openai\"}")).ToDictionary(p => Json.Str(p, "service"));
            var off = notAllowed["claude"];
            Assert(Json.Str(off, "reason") == "plan_off_in_settings" && ((IList)off["windows"]).Count == 2, "A plan the user has not allowed must show its room and say so.");
            Assert(Json.Str(notAllowed["openai"], "reason") == "same_plan_as_coordinator", "The user was sent to Settings for the coordinator's own plan, which no setting makes worth a task.");
        }

        private static void PlanStateReasons()
        {
            NetworkBackoff.Clear();
            var now = DateTime.Now;
            Func<Snapshot, RuntimeScan, Requirements, string, PlanState> state = (snap, scan, req, service) => Candidates.PlanStates(snap, scan, req, now, null).FirstOrDefault(p => p.Service == service);
            var asking = Asking("openai", "claude", "openai");
            asking.Plan = false;

            var low = PlanUsage("plan", 70, 30, now);
            var reserve = state(Fixture(now, low), Scan(), asking, "claude");
            Assert(reserve.Reason == "plan_reserve" && reserve.Until == low.Windows[0].ResetsAt, "A plan at its reserve does not say until when.");
            // Opus alone is used up: the other models can still take a task, and the window is shown.
            var opus = PlanUsage("plan", 20, 30, now);
            opus.Windows.Add(new UsageWindow { Label = "Week", Suffix = "Opus", Short = "m", Used = 100, ResetsAt = now.AddDays(2), StartedAt = now.AddDays(-5) });
            var partly = state(Fixture(now, opus), Scan(), asking, "claude");
            Assert(partly.Reason == null && partly.Windows.Count == 3 && partly.Windows.Any(w => w.Name == "7d Opus" && w.RemainingPercent == 0), "One model's used-up window closed the whole plan, or is not shown.");
            var soon = state(Fixture(now, PlanUsage("plan", 20, 30, now, TimeSpan.FromMinutes(30))), Scan(), asking, "claude");
            Assert(soon.Expiring && !partly.Expiring, "Room about to be lost is not marked.");

            var old = PlanUsage("plan", 20, 30, now);
            old.At = now.AddHours(-2);
            var stale = state(Fixture(now, old), Scan(), asking, "claude");
            Assert(stale.Reason == "plan_usage_unknown" && stale.Windows.Count == 2 && stale.ReadAt == old.At, "An old reading must be shown with its time, and never count as room.");
            var unread = Fixture(now);
            unread.Providers.RemoveAll(p => p.Id == "claude");
            Assert(state(unread, Scan(), asking, "claude").Reason == "plan_usage_unknown" && state(unread, Scan(), asking, "claude").Windows.Count == 0, "A plan without a reading has made-up room.");

            var none = new RuntimeScan();
            Assert(state(Fixture(now), none, asking, "claude").Reason == "no_runtime" && state(unread, none, asking, "claude") == null, "A read plan without its agent must say no_runtime, and an unknown one stay out.");
            none.Unsupported.Add(new UnsupportedRuntime { Runtime = "claude", Name = "Claude Code", Where = "windows", Reason = "place_not_verified" });
            Assert(state(Fixture(now), none, asking, "claude").Reason == "place_not_verified", "The reason the agent cannot be used is lost.");
            Assert(state(Fixture(now), Scan(), new Requirements { PlansAllowed = new[] { "claude" } }, "claude").Reason == "coordinator_unknown", "Without a coordinator its own plan cannot be told apart.");
        }

        private static void PlanDispatch()
        {
            NetworkBackoff.Clear();
            var now = DateTime.Now;
            var snap = Fixture(now);
            var scan = Scan();
            WithPlansAllowed(() =>
            {
                var server = new McpServer(() => snap, () => false, null, null, () => scan);
                var claude = Call(server, "describe_dispatch", "{\"service\":\"claude\",\"model\":\"sonnet\",\"runtime\":\"claude\",\"coordinator\":\"openai\",\"workspace\":\"C:\\\\work\\\\repo\"}");
                var args = ((IList)claude["arguments"]).Cast<object>().Select(a => (string)a).ToList();
                Assert(Json.Bool(claude, "supported") && Json.Str(claude, "program") == "wsl.exe" && Json.Str(claude, "environment_policy") == "clean" &&
                    Json.Str(claude, "billing") == "included_in_plan", "A plan agent's description lacks its clean environment or billing: " + Json.Serialize(claude));
                int env = args.IndexOf("env");
                Assert(env > 0 && args[env + 1] == "-i" && args[env + 2] == "HOME=/home/me" && args.Contains("/home/me/.local/bin/claude"),
                    "Claude Code in WSL must start through env -i with its home: " + string.Join(" ", args));
                Assert(!args.Any(a => a.StartsWith("ANTHROPIC", StringComparison.Ordinal)) && args.Contains("--safe-mode") && args.Contains("--restricted") && args.Contains("sonnet"),
                    "Claude Code's arguments are wrong: " + string.Join(" ", args));
                var check = Json.Obj(claude, "sign_in_check");
                var checkArgs = ((IList)check["arguments"]).Cast<object>().Select(a => (string)a).ToList();
                Assert(Json.Str(check, "program") == "wsl.exe" && checkArgs[checkArgs.IndexOf("--cd") + 1] == "~" && checkArgs.Contains("-i") &&
                    checkArgs.Skip(checkArgs.Count - 3).SequenceEqual(new[] { "auth", "status", "--json" }) && Json.Str(check, "json_field") == "authMethod" && Json.Str(check, "expect") == "claude.ai",
                    "Claude Code's sign-in check is wrong: " + string.Join(" ", checkArgs));

                var codex = Call(server, "describe_dispatch", "{\"service\":\"openai\",\"model\":\"gpt-a\",\"runtime\":\"codex\",\"coordinator\":\"claude\",\"mode\":\"modify\",\"workspace\":\"C:\\\\work\\\\tree\"}");
                var codexArgs = ((IList)codex["arguments"]).Cast<object>().Select(a => (string)a).ToList();
                Assert(Json.Str(codex, "program") == "wsl.exe" && Json.Str(codex, "environment_policy") == "clean" && codexArgs.Contains("workspace-write") &&
                    codexArgs[codexArgs.IndexOf("--cd") + 1] == @"C:\work\tree" && codexArgs[codexArgs.IndexOf("-C") + 1] == "." &&
                    codexArgs.Contains("PATH=/home/me/.npm-global/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin") &&
                    codexArgs.Contains("forced_login_method=\"chatgpt\"") && codexArgs.Contains("gpt-a"),
                    "Codex in WSL is described wrongly: " + string.Join(" ", codexArgs));
                Assert(Json.Str(Json.Obj(codex, "sign_in_check"), "text") == "Logged in using ChatGPT", "Codex's sign-in check is wrong.");

                // Codex on Windows is not verified: its read-only sandbox refused to read the workspace.
                var onWindows = Candidates.PlanAccess("openai", "codex", "windows", null);
                onWindows.Program = @"C:\Users\me\AppData\Local\OpenAI\Codex\bin\abc\codex.exe";
                var refused = Dispatch.Describe(onWindows, "gpt-a", null, @"C:\work", "windows", null, null);
                Assert(!refused.Supported && refused.Reason.Contains("not been verified on Windows"), "Codex on Windows was described: " + refused.Reason);

                Assert(Json.Str(Call(server, "describe_dispatch", "{\"service\":\"openai\",\"model\":\"gpt-a\",\"runtime\":\"codex\",\"coordinator\":\"openai\"}"), "error").Contains("save nothing"),
                    "describe_dispatch described the coordinator's own plan.");
                Assert(Json.Str(Call(server, "describe_dispatch", "{\"service\":\"openai\",\"model\":\"gpt-a\",\"runtime\":\"codex\"}"), "error").Contains("coordinator"),
                    "describe_dispatch described a plan without a coordinator.");
                Assert(Json.Str(Call(server, "describe_dispatch", "{\"service\":\"openai\",\"model\":\"gpt-zzz\",\"runtime\":\"codex\",\"coordinator\":\"claude\"}"), "error").Contains("does not offer"),
                    "describe_dispatch described a model the plan does not offer.");
            });
            var pi = Call(new McpServer(() => snap, () => false, null, null, () => scan), "describe_dispatch", "{\"service\":\"openrouter\",\"model\":\"z/large:free\",\"runtime\":\"pi\"}");
            Assert(Json.Bool(pi, "supported") && !pi.ContainsKey("environment_policy") && !pi.ContainsKey("sign_in_check"), "A free agent got a plan agent's description.");
            Assert(Json.Str(Call(new McpServer(() => snap, () => false, null, null, () => scan), "describe_dispatch",
                "{\"service\":\"claude\",\"model\":\"sonnet\",\"runtime\":\"claude\",\"coordinator\":\"openai\"}"), "error").Contains("not allowed"), "A plan the user did not allow was described.");
        }

        private static void PlanClaim()
        {
            NetworkBackoff.Clear();
            var now = DateTime.Now;
            var low = PlanUsage("chatgpt", 70, 10, now);
            Snapshot snap = Fixture(now);
            var scan = Scan();
            WithPlansAllowed(() =>
            {
                var book = new LeaseBook(null);
                var server = new McpServer(() => snap, () => false, null, null, () => scan, book);
                const string claim = "{\"service\":\"openai\",\"model\":\"gpt-a\",\"runtime\":\"codex\",\"coordinator\":\"claude\",\"client\":\"test\"}";
                var lease = Call(server, "claim_capacity", claim);
                Assert(Json.Str(lease, "lease_id") != null && Json.Str(lease, "pool") == "openai:plan" && Json.Str(lease, "billing") == "included_in_plan" &&
                    Json.Str(Json.Obj(lease, "plan"), "binding_window") != null, "A plan lease lacks its pool, billing or windows: " + Json.Serialize(lease));
                var second = Call(server, "claim_capacity", claim);
                Assert(Json.Bool(second, "refused") && Json.Str(Json.Obj(Json.Obj(second, "headroom"), "blocking"), "reason") == "leased", "A plan took two tasks at once.");
                Call(server, "release_capacity", "{\"lease_id\":\"" + Json.Str(lease, "lease_id") + "\",\"outcome\":\"completed\",\"requests\":2}");

                snap = Fixture(now, null, low);   // The 5-hour window fell below the reserve since the list was made.
                var refused = Call(server, "claim_capacity", claim);
                Assert(Json.Bool(refused, "refused") && Json.Str(Json.Obj(Json.Obj(refused, "headroom"), "blocking"), "reason") == "plan_reserve", "A reserve reached after the list did not refuse the lease.");
                Assert(book.Record("openai", "gpt-a", now.AddMinutes(1)).Completed == 1, "A plan task was not counted in the model's track record.");
            });
        }
    }
}
