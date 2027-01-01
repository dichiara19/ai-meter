using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Windows;

namespace AIMeter
{
    /// <summary>What the card, Settings and the MCP tools say about the Token Plan before, during and after a failure.</summary>
    internal static partial class MimoTokenPlanTests
    {
        private static void RegisterStates(Action<string, Action> test)
        {
            test("A Token Plan key just pasted shows as saved until the service refuses that very key", PastedPlanKeyIsNotRefused);
            test("An extra key without a notice of its own that is refused says so, and a replacement shows as saved", RefusedSideKeyText);
            test("A plan-only card whose first read fails for a moment asks for no pay-as-you-go key", PlanOutageAsksForNoKey);
            test("A plan-only card says when the Token Plan answers without usage", PlanWithoutUsage);
            test("A pay-as-you-go answer without a balance still reads the Token Plan", AnswerWithoutBalanceKeepsPlan);
            test("A plan-only card with only cached rows reports a cached reading of their own time", PlanOutageReportsCache);
            test("A Token Plan key refused after a good reading drops its rows, says so through its backoff and recovers with a new key", RevokedPlanKeyDropsItsRows);
            test("A Token Plan key refused after a good reading leaves the pay-as-you-go account as it was", RevokedPlanKeyKeepsPayAsYouGo);
            test("A temporary Token Plan failure after a good reading keeps its cached rows and asks for no key", TemporaryPlanFailureKeepsRows);
            test("A removed Token Plan key drops its rows during a pay-as-you-go backoff and a main-request failure", RemovedPlanKeyDropsRowsDuringBackoff);
            test("ExtraKeyRevision moves when a slot is offered, refused and settled, and not on a no-op refresh", ExtraKeyRevisionTracksChanges);
            test("A saved slot key wins over the environment for the beside lookup, and a discovered key keeps its own address", BesideKeyPrecedenceAndPairing);
            test("A refused discovered Token Plan key shows the refusal notice in Settings beside Add key", RefusedDiscoveredKeyShowsNotice);
            test("Removing the Token Plan key clears the cluster address offer", RemovedPlanKeyClearsBaseOffer);
        }

        /// <summary>Runs with the given MiMo keys saved, key discovery off and no offer, refusal or backoff left from another test.</summary>
        private static void WithKeys(string main, string plan, string address, Action run)
        {
            NetworkBackoff.Clear();
            ClearOffers();
            using (new WithoutDiscovery())
            {
                try
                {
                    if (main != null) ApiKeys.Save("mimo", main);
                    if (plan != null) ApiKeys.Save("mimo.plan", plan);
                    if (address != null) ApiKeys.Save("mimo.base", address);
                    run();
                }
                finally
                {
                    foreach (string id in new[] { "mimo", "mimo.plan", "mimo.base" }) ApiKeys.Remove(id);
                    NetworkBackoff.Clear();
                    ClearOffers();
                }
            }
        }

        /// <summary>The texts of the key rows that the service's page in Settings shows.</summary>
        private static List<string> SettingsTexts(ServiceDefinition d)
        {
            // Only the rows are built: a window and a running controller are not needed.
            var window = (SettingsWindow)FormatterServices.GetUninitializedObject(typeof(SettingsWindow));
            typeof(SettingsWindow).GetField("C", Private).SetValue(window, FormatterServices.GetUninitializedObject(typeof(Controller)));
            var rows = new List<FrameworkElement>();
            typeof(SettingsWindow).GetMethod("AddKeyRows", Private).Invoke(window, new object[] { rows, d });
            return rows.SelectMany(r => Texts(r)).ToList();
        }

        private static bool SaysRefused(IEnumerable<string> texts) { return texts.Any(t => t != null && t.Contains("not accepted")); }

        private static List<Dictionary<string, object>> Suggested(ProviderState state)
        {
            var snap = new Snapshot();
            snap.Providers.Add(state);
            return ((IList)McpCall(new McpServer(() => snap, () => false), "suggest_service")["services"]).OfType<Dictionary<string, object>>().ToList();
        }

        private static void PastedPlanKeyIsNotRefused()
        {
            int status = 401;
            using (var payg = new Recorder(PaygAnswer))
            using (var plan = new Recorder(Sample, path => status))
                WithKeys(PayAsYouGoKey, null, null, () =>
                {
                    var p = Provider(payg.Url);
                    Fetch(p, Token(p));   // Without a plan key, Settings offers the slot.

                    ApiKeys.Save("mimo.plan", TokenPlanKey("ams"));
                    Assert(!SaysRefused(SettingsTexts(Definition())), "A plan key just pasted was called refused before any request.");

                    Fetch(p, Token(p));   // The cluster address is still missing, so nothing is sent.
                    lock (plan.Requests) Assert(plan.Requests.Count == 0, "The fixture sent the plan key without an address.");
                    Assert(!SaysRefused(SettingsTexts(Definition())), "A plan key that was never sent was called refused.");
                    lock (DefinedProvider.NeedsExtraKey)
                        Assert(!DefinedProvider.NeedsExtraKey.Contains("mimo.plan") && DefinedProvider.NeedsExtraKey.Contains("mimo.base"),
                            "The offers do not name the address alone.");

                    // A real refusal is told, and stays told while the refused key waits for its next try.
                    ApiKeys.Save("mimo.base", plan.Url + "/v1");
                    Fetch(p, Token(p));
                    Assert(SaysRefused(SettingsTexts(Definition())), "A refused plan key was shown as saved.");
                    Fetch(p, Token(p));
                    lock (plan.Requests) Assert(plan.Requests.Count == 1, "The refused key was sent again at once.");
                    Assert(SaysRefused(SettingsTexts(Definition())), "The refusal was forgotten during its backoff.");

                    // Another key has not been refused, not even before the next read; once refused, it is told too.
                    ApiKeys.Save("mimo.plan", TokenPlanKey("sgp"));
                    Assert(!SaysRefused(SettingsTexts(Definition())), "A replacement key inherited the old key's refusal.");
                    Fetch(p, Token(p));
                    Assert(SaysRefused(SettingsTexts(Definition())), "The replacement key's own refusal was not told.");

                    // The same key at another address has not been tried there.
                    status = 200;
                    ApiKeys.Save("mimo.base", plan.Url + "/v1/other");
                    Fetch(p, Token(p));
                    Assert(!SaysRefused(SettingsTexts(Definition())) && Live(p).Windows.Count == 8, "An accepted plan key kept the refusal.");
                });
        }

        private static void RefusedSideKeyText()
        {
            using (var server = new Recorder("{\"p\":10}", path => path.Contains("credits") ? 403 : 200))
            using (new WithoutDiscovery())
            {
                var d = ServiceDefinition.FromJson(SideKeyDefinition.Replace("{0}", server.Url), "test");
                ApiKeys.Save("mimo-test-side", "main-key");
                ApiKeys.Save("mimo-test-side.management", "side-key-a");
                try
                {
                    Fetch(new DefinedProvider(d), "main-key");
                    Assert(SaysRefused(SettingsTexts(d)), "A refused extra key was shown as saved.");
                    ApiKeys.Save("mimo-test-side.management", "side-key-b");
                    Assert(!SaysRefused(SettingsTexts(d)), "A replacement extra key inherited the refusal.");
                }
                finally
                {
                    ApiKeys.Remove("mimo-test-side");
                    ApiKeys.Remove("mimo-test-side.management");
                    lock (DefinedProvider.NeedsExtraKey) DefinedProvider.NeedsExtraKey.Remove("mimo-test-side.management");
                }
            }
        }

        private static void PlanOutageAsksForNoKey()
        {
            foreach (int failure in new[] { 429, 500, 503 })
            {
                int status = failure;
                using (var plan = new Recorder(Sample, path => status))
                    WithKeys(null, TokenPlanKey("ams"), plan.Url + "/v1", () =>
                    {
                        var p = Provider(plan.Url);
                        // The second read of a 429 is held back by its backoff: that must not bring the notice back.
                        for (int read = 0; read < 2; read++)
                        {
                            Fetch(p, null);
                            var state = Collect(p);
                            Assert(state.Usage == null && !state.NeedsLogin && state.Notice == null,
                                "A " + failure + " on the first Token Plan read asked for a sign-in: " + state.Notice);
                        }

                        NetworkBackoff.Clear();
                        status = 401;
                        Fetch(p, null);
                        Assert(Collect(p).NeedsLogin && Problem(p).Contains("Token Plan key") && ProblemFix(p) == "slot:plan",
                            "A refusal after a " + failure + " was not told.");

                        // Without any key at all, the card still asks for one.
                        ApiKeys.Remove("mimo.plan");
                        Fetch(p, null);
                        Assert(Collect(p).NeedsLogin && Problem(p).Contains("pay-as-you-go") && ProblemFix(p) == null,
                            "A card without any key stopped asking for one.");
                    });
            }
        }

        private static void PlanWithoutUsage()
        {
            using (var plan = new Recorder("{\"object\":\"token_plan\"}"))
                WithKeys(null, TokenPlanKey("ams"), plan.Url + "/v1", () =>
                {
                    var p = Provider(plan.Url);
                    Fetch(p, null);
                    Assert(Live(p) == null && Problem(p) == "The service answered without usage data" && ProblemFix(p) == "slot:plan",
                        "An answer without usage did not say so: " + Problem(p));
                });
        }

        private static void AnswerWithoutBalanceKeepsPlan()
        {
            using (var payg = new Recorder("{\"balance_infos\":[]}"))
            using (var plan = new Recorder(Sample))
            {
                WithKeys(PayAsYouGoKey, TokenPlanKey("ams"), plan.Url + "/v1", () =>
                {
                    var p = Provider(payg.Url);
                    Fetch(p, Token(p));
                    var state = Collect(p);
                    Assert(state.Usage != null && state.Usage.Windows.Count == 3 && state.Usage.Windows[0].Label == "Plan credits",
                        "A pay-as-you-go answer without a balance hid the Token Plan.");
                    Assert(state.Notice == L.T("The service answered without usage data") && state.Fix == "settings",
                        "The plan rows hid that the pay-as-you-go answer had no balance: " + state.Notice);
                    Assert(Spend(p) == null && Suggested(state).Count == 1, "The plan was not suggested, or carried pay-as-you-go spending.");
                    lock (plan.Requests) Assert(plan.Requests.Count == 1 && !plan.Requests[0].Contains("sk-"), "The plan was not read with its own key alone.");
                });

                // Without a plan key, the same answer leaves the card as it was: no rows and the notice.
                WithKeys(PayAsYouGoKey, null, null, () =>
                {
                    var p = Provider(payg.Url);
                    Fetch(p, Token(p));
                    Assert(Live(p) == null && Problem(p) == "The service answered without usage data", "An answer without a balance lost its notice.");
                });
            }
        }

        private static void PlanOutageReportsCache()
        {
            int status = 200;
            using (var plan = new Recorder(Sample, path => status))
                WithKeys(null, TokenPlanKey("ams"), plan.Url + "/v1", () =>
                {
                    var p = Provider(plan.Url);
                    Fetch(p, null);
                    Assert(Collect(p).Usage.Source == "live", "The fixture did not start with a live reading.");
                    var readAt = ((Dictionary<int, Usage>)typeof(DefinedProvider).GetField("moreCache", Private).GetValue(p)).Values.Single().At;

                    status = 503;
                    Fetch(p, null);
                    var state = Collect(p);
                    Assert(state.Usage.Windows.Count == 3 && state.Usage.Windows.All(w => w.CachedAt == readAt), "The outage did not leave the three cached rows.");
                    Assert(state.Usage.Source == "cache" && state.Usage.At == readAt,
                        "A card with only cached rows was reported as " + state.Usage.Source + " at another time than its rows.");
                    Assert(!state.NeedsLogin && state.Notice == null, "An outage asked for a sign-in.");

                    status = 200;
                    Fetch(p, null);
                    Assert(Collect(p).Usage.Source == "live" && Live(p).Windows.All(w => !w.CachedAt.HasValue), "The reading did not become live again.");
                });
        }

        /// <summary>Lets the Token Plan's refusal backoff pass, without waiting for its hour.</summary>
        private static void EndPlanRefusalBackoff(DefinedProvider p)
        {
            var blocked = (Dictionary<int, DateTime>)typeof(DefinedProvider).GetField("moreBlocked", Private).GetValue(p);
            Assert(blocked.Count == 1, "The refused Token Plan key was not held back.");
            blocked[blocked.Keys.Single()] = DateTime.Now.AddMinutes(-1);
        }

        private static void AssertPlanRefusalShown(DefinedProvider p, string when)
        {
            var state = Collect(p);
            Assert(state.Usage == null, "The rows of a refused Token Plan key stayed on the card " + when + ".");
            Assert(state.NeedsLogin && state.Notice == L.T("The Token Plan key was not accepted: check it in Settings under Token Plan key.") && state.Fix == "slot:plan",
                "The card did not say that the Token Plan key was refused " + when + ": " + state.Notice);
            Assert(SaysRefused(SettingsTexts(Definition())), "Settings showed the refused Token Plan key as saved " + when + ".");
        }

        private static void RevokedPlanKeyDropsItsRows()
        {
            foreach (int refusal in new[] { 401, 403 })
            {
                int status = 200;
                using (var plan = new Recorder(Sample, path => status))
                    WithKeys(null, TokenPlanKey("ams"), plan.Url + "/v1", () =>
                    {
                        var p = Provider(plan.Url);
                        Fetch(p, null);
                        Assert(Collect(p).Usage.Windows.Count == 3 && !Collect(p).NeedsLogin, "The fixture did not start with the plan's rows.");

                        status = refusal;
                        Fetch(p, null);
                        AssertPlanRefusalShown(p, "after a " + refusal);

                        // While the refused key waits, neither its rows nor a clean card come back.
                        Fetch(p, null);
                        lock (plan.Requests) Assert(plan.Requests.Count == 2, "The refused key was sent again at once.");
                        AssertPlanRefusalShown(p, "during the backoff of a " + refusal);

                        // An outage at the next try says nothing new about the key: the refusal stands.
                        EndPlanRefusalBackoff(p);
                        status = 500;
                        Fetch(p, null);
                        lock (plan.Requests) Assert(plan.Requests.Count == 3, "The refused key was not tried again after its backoff.");
                        AssertPlanRefusalShown(p, "after an outage that followed a " + refusal);

                        // A new key is read at once, whatever the old key's refusal blocked.
                        status = refusal;
                        EndPlanRefusalBackoff(p);
                        Fetch(p, null);
                        status = 200;
                        ApiKeys.Save("mimo.plan", TokenPlanKey("sgp"));
                        Fetch(p, null);
                        var state = Collect(p);
                        Assert(state.Usage != null && state.Usage.Source == "live" && state.Usage.Windows.Count == 3 && state.Usage.Windows.All(w => !w.CachedAt.HasValue),
                            "A new Token Plan key did not bring live rows back after a " + refusal + ".");
                        Assert(!state.NeedsLogin && state.Notice == null && !SaysRefused(SettingsTexts(Definition())), "The old key's refusal outlived it: " + state.Notice);
                    });
            }
        }

        private static void RevokedPlanKeyKeepsPayAsYouGo()
        {
            int status = 200;
            using (var payg = new Recorder(PaygAnswer))
            using (var plan = new Recorder(Sample, path => status))
                WithKeys(PayAsYouGoKey, TokenPlanKey("ams"), plan.Url + "/v1", () =>
                {
                    var p = Provider(payg.Url);
                    Fetch(p, Token(p));
                    Assert(Live(p).Windows.Count == 8, "The fixture did not start with both accounts.");

                    status = 401;
                    for (int read = 0; read < 2; read++)   // The refusal, then a read during its backoff.
                    {
                        Fetch(p, Token(p));
                        var live = Live(p);
                        Assert(live.Windows.Count == 5 && live.Windows.All(w => !w.CachedAt.HasValue) && !live.Windows.Any(w => w.Label == "Plan credits"),
                            "The plan's refusal kept its rows, or dropped the pay-as-you-go ones: " + live.Windows.Count);
                        Assert(Spend(p) != null && Problem(p) == null && !Collect(p).NeedsLogin, "The plan's refusal disturbed the pay-as-you-go account.");
                        Assert(SaysRefused(SettingsTexts(Definition())), "Settings did not say that the plan key was refused.");
                    }
                    lock (plan.Requests) Assert(plan.Requests.Count == 2, "The refused key was sent again at once.");
                    lock (payg.Requests) Assert(payg.Requests.Count == 9, "The plan's refusal held back the pay-as-you-go requests: " + payg.Requests.Count);

                    status = 200;
                    ApiKeys.Save("mimo.plan", TokenPlanKey("sgp"));
                    Fetch(p, Token(p));
                    Assert(Live(p).Windows.Count == 8 && Live(p).Windows.All(w => !w.CachedAt.HasValue), "A new plan key did not bring its rows back.");
                });
        }

        private static void TemporaryPlanFailureKeepsRows()
        {
            foreach (int failure in new[] { 429, 500, 503 })
            {
                int status = 200;
                using (var plan = new Recorder(Sample, path => status))
                    WithKeys(null, TokenPlanKey("ams"), plan.Url + "/v1", () =>
                    {
                        var p = Provider(plan.Url);
                        Fetch(p, null);
                        status = failure;
                        for (int read = 0; read < 2; read++)
                        {
                            Fetch(p, null);
                            var state = Collect(p);
                            Assert(state.Usage != null && state.Usage.Source == "cache" && state.Usage.Windows.Count == 3 && state.Usage.Windows.All(w => w.CachedAt.HasValue),
                                "A " + failure + " dropped the plan's cached rows.");
                            Assert(!state.NeedsLogin && state.Notice == null && !SaysRefused(SettingsTexts(Definition())), "A " + failure + " asked for another key: " + state.Notice);
                        }
                    });
            }
        }

        // ------------------------------------------------------------ review fixes: reconciliation, revision, beside, notices

        /// <summary>Collect with network allowed, so ReconcileOwnAccounts runs before the backoff gate; the backoff
        /// itself keeps Fetch from sending anything.</summary>
        private static ProviderState CollectNetwork(DefinedProvider p)
        {
            typeof(AgentCosts).GetField("scannedAt", Private).SetValue(null, DateTime.Now);
            p.InvalidateNetwork();   // Age fetchedAt so the due tick reconciles at once.
            return p.Collect(new Probe(Settings.Current) { AllowNetwork = true });
        }

        private static bool IsPlanRow(UsageWindow w)
        {
            return w.Label == "Plan credits" || w.Label == "Credits left" || w.Label == "Monthly credits";
        }

        private static void RemovedPlanKeyDropsRowsDuringBackoff()
        {
            // Both accounts work, then the pay-as-you-go request is rate-limited: the Token Plan rows must still drop
            // when their key is removed, because Collect reconciles before the backoff gate.
            int paygStatus = 200;
            using (var payg = new Recorder(PaygAnswer, path => paygStatus))
            using (var plan = new Recorder(Sample))
                WithKeys(PayAsYouGoKey, TokenPlanKey("ams"), plan.Url + "/v1", () =>
                {
                    var p = Provider(payg.Url);
                    Fetch(p, Token(p));
                    Assert(Live(p).Windows.Count == 8, "The fixture did not start with both accounts.");

                    paygStatus = 429;
                    Fetch(p, Token(p));   // The main request is rate-limited; backoff holds the next one.
                    Assert(!NetworkBackoff.Ready("mimo"), "The fixture did not enter pay-as-you-go backoff.");
                    Assert(Live(p).Windows.Count == 8, "The rate limit dropped rows it should have kept.");

                    ApiKeys.Remove("mimo.plan");
                    ApiKeys.Remove("mimo.base");
                    var state = CollectNetwork(p);
                    Assert(state.Usage == null || !state.Usage.Windows.Any(IsPlanRow),
                        "The removed Token Plan key left its rows on the card during pay-as-you-go backoff.");
                    lock (plan.Requests) Assert(plan.Requests.Count == 1, "The backoff sent another Token Plan request.");
                });

            // The same reconciliation runs in Fetch's catch block when the main request fails with a non-refusal error.
            int status = 200;
            using (var payg = new Recorder(PaygAnswer, path => status))
            using (var plan = new Recorder(Sample))
                WithKeys(PayAsYouGoKey, TokenPlanKey("ams"), plan.Url + "/v1", () =>
                {
                    var p = Provider(payg.Url);
                    Fetch(p, Token(p));
                    Assert(Live(p).Windows.Count == 8, "The fixture did not start with both accounts.");

                    status = 500;
                    ApiKeys.Remove("mimo.plan");
                    ApiKeys.Remove("mimo.base");
                    Fetch(p, Token(p));   // The main request fails; Fetch's catch reconciles the removed plan key.
                    var live = Live(p);
                    Assert(live == null || !live.Windows.Any(IsPlanRow),
                        "The removed Token Plan key left its rows after a main-request failure.");
                });
        }

        private static void ExtraKeyRevisionTracksChanges()
        {
            ClearOffers();
            using (var payg = new Recorder(PaygAnswer))
            using (new WithoutDiscovery())
            {
                ApiKeys.Save("mimo", PayAsYouGoKey);
                try
                {
                    var p = Provider(payg.Url);
                    int before = DefinedProvider.ExtraKeyRevision;

                    // A missing plan key offers the slot: the revision moves.
                    Fetch(p, Token(p));
                    lock (DefinedProvider.NeedsExtraKey)
                        Assert(DefinedProvider.NeedsExtraKey.Contains("mimo.plan"), "The plan slot was not offered.");
                    Assert(DefinedProvider.ExtraKeyRevision > before, "Offering a slot did not move ExtraKeyRevision.");

                    // A no-op refresh (same absent key) does not move it again.
                    before = DefinedProvider.ExtraKeyRevision;
                    Fetch(p, Token(p));
                    Assert(DefinedProvider.ExtraKeyRevision == before, "A no-op refresh moved ExtraKeyRevision.");

                    // A refused key moves it again.
                    int status = 401;
                    using (var plan = new Recorder(Sample, path => status))
                    {
                        ApiKeys.Save("mimo.plan", TokenPlanKey("ams"));
                        ApiKeys.Save("mimo.base", plan.Url + "/v1");
                        before = DefinedProvider.ExtraKeyRevision;
                        Fetch(p, Token(p));
                        Assert(DefinedProvider.ExtraKeyRevision > before, "Refusing a key did not move ExtraKeyRevision.");

                        // Settling the slot (a good answer) moves it again.
                        status = 200;
                        EndPlanRefusalBackoff(p);
                        before = DefinedProvider.ExtraKeyRevision;
                        Fetch(p, Token(p));
                        Assert(DefinedProvider.ExtraKeyRevision > before, "Settling a slot did not move ExtraKeyRevision.");
                    }
                }
                finally
                {
                    ApiKeys.Remove("mimo");
                    ApiKeys.Remove("mimo.plan");
                    ApiKeys.Remove("mimo.base");
                    ClearOffers();
                }
            }
        }

        private static void BesideKeyPrecedenceAndPairing()
        {
            // SentCredential prefers the saved key over the environment for a named slot, as SlotValueOf does,
            // while the main credential (slot == null) prefers the environment, as Token() does. Build the slot
            // spec inline: the shipped MiMo "plan" slot names no environment variable of its own.
            var d = Definition();
            var spec = new Dictionary<string, object>
            {
                { "env", new[] { "MIMO_TEST_PLAN" } },
                { "pattern", "^tp-\\S+$" },
            };
            Environment.SetEnvironmentVariable("MIMO_TEST_PLAN", TokenPlanKey("cn"), EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("MIMO_TEST_MAIN", PayAsYouGoKey, EnvironmentVariableTarget.Process);
            try
            {
                var sentCredential = typeof(DefinedProvider).GetMethod("SentCredential", Private);

                // Saved key wins over env for a named slot.
                ApiKeys.Save("mimo.plan", TokenPlanKey("sgp"));
                try
                {
                    var sent = sentCredential.Invoke(null, new object[] { d, spec, "plan" }) as string;
                    Assert(sent == TokenPlanKey("sgp"), "A named slot preferred the environment over the saved key: " + sent);
                }
                finally { ApiKeys.Remove("mimo.plan"); }

                // Without a saved key, the environment wins for a named slot.
                var fromEnv = sentCredential.Invoke(null, new object[] { d, spec, "plan" }) as string;
                Assert(fromEnv == TokenPlanKey("cn"), "A named slot did not fall back to the environment: " + fromEnv);

                // The main credential (slot == null) still prefers the environment, as Token() does.
                var authSpec = new Dictionary<string, object> { { "env", new[] { "MIMO_TEST_MAIN" } } };
                ApiKeys.Save("mimo", "sk-" + new string('1', 48));
                try
                {
                    var main = sentCredential.Invoke(null, new object[] { d, authSpec, null }) as string;
                    Assert(main == PayAsYouGoKey, "The main credential preferred the saved key over the environment: " + main);
                }
                finally { ApiKeys.Remove("mimo"); }
            }
            finally
            {
                Environment.SetEnvironmentVariable("MIMO_TEST_PLAN", null, EnvironmentVariableTarget.Process);
                Environment.SetEnvironmentVariable("MIMO_TEST_MAIN", null, EnvironmentVariableTarget.Process);
            }

            // A discovered key and its beside address come from the same snapshot.
            var baseSpec = Json.Obj(Json.Obj(d.Raw, "keys"), "base");
            var planSpec = Json.Obj(Json.Obj(d.Raw, "keys"), "plan");
            string home = Home(@".local\share\mimocode\auth.json",
                AuthJson("xiaomi-token-plan-ams", TokenPlanKey("ams"), ClusterBase("ams")));
            var found = KeyFinder.SearchAll(d, ServiceDefinition.Strings(planSpec, "ids"), null, home, true).First();
            Assert(DefinedProvider.FoundBeside(d, baseSpec, null, found) == ClusterBase("ams"),
                "The address was not read beside the discovered key's own entry.");
        }

        private static void RefusedDiscoveredKeyShowsNotice()
        {
            // SlotNotice with saved=true matches SavedSlotNotice; with saved=false it resolves the effective
            // credential and reports a refusal recorded for that very scope.
            var d = Definition();
            ClearOffers();
            int status = 401;
            using (var payg = new Recorder(PaygAnswer))
            using (var plan = new Recorder(Sample, path => status))
                WithKeys(PayAsYouGoKey, TokenPlanKey("ams"), plan.Url + "/v1", () =>
                {
                    var p = Provider(payg.Url);
                    Fetch(p, Token(p));
                    Assert(SaysRefused(SettingsTexts(d)), "A refused plan key was not shown as refused in Settings.");
                    Assert(DefinedProvider.SlotNotice(d, "plan", true) == DefinedProvider.SavedSlotNotice(d, "plan"),
                        "SlotNotice(saved:true) diverged from SavedSlotNotice.");

                    // The refused scope is recorded; SlotNotice(saved:false) resolves the same saved value through
                    // SlotValueOf and must report the same refusal, not the generic description.
                    var notice = DefinedProvider.SlotNotice(d, "plan", false);
                    Assert(notice != null && notice.Contains("not accepted"),
                        "SlotNotice(saved:false) did not report the refusal for the resolved credential: " + notice);
                });
        }

        private static void RemovedPlanKeyClearsBaseOffer()
        {
            ClearOffers();
            using (var payg = new Recorder(PaygAnswer))
            using (var plan = new Recorder(Sample))
                WithKeys(PayAsYouGoKey, TokenPlanKey("ams"), null, () =>
                {
                    var p = Provider(payg.Url);
                    // A plan key without a cluster address offers "mimo.base".
                    Fetch(p, Token(p));
                    lock (DefinedProvider.NeedsExtraKey)
                        Assert(DefinedProvider.NeedsExtraKey.Contains("mimo.base"), "The cluster address was not offered.");

                    // Removing the plan key settles the dependent "mimo.base" offer too.
                    ApiKeys.Remove("mimo.plan");
                    Fetch(p, Token(p));
                    lock (DefinedProvider.NeedsExtraKey)
                        Assert(!DefinedProvider.NeedsExtraKey.Contains("mimo.base"),
                            "Removing the Token Plan key left the cluster address offered.");
                });
        }
    }
}
