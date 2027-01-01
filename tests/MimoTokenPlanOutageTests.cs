using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AIMeter
{
    /// <summary>
    /// The Token Plan's keys while the pay-as-you-go request is held back or failing, and keys found in a MiMo Code home
    /// rather than saved. Every home is a fixture, and every address in one is a loopback server.
    /// </summary>
    internal static partial class MimoTokenPlanTests
    {
        private static void RegisterOutages(Action<string, Action> test)
        {
            test("Removing only the cluster address during a pay-as-you-go outage offers the address", RemovedAddressDuringOutage);
            test("Replacing, then removing the Token Plan key during an outage offers the key", ReplacedThenRemovedKeyDuringOutage);
            test("A Token Plan key without an address, removed during an outage, withdraws the address offer", KeyWithoutAddressRemovedDuringOutage);
            test("An outage keeps a Token Plan refusal and the pay-as-you-go account as they are", OutageKeepsRefusalAndPayAsYouGo);
            test("A held-back card looks for keys once per interval, WSL included, and at once after a refresh", OutageLooksForKeysOncePerInterval);
            test("Settings looks for a discovered key only when one was refused", SlotNoticeSearchesOnlyAfterRefusal);
            test("A discovered Token Plan key is sent to its own cluster, also after a switch", DiscoveredKeyGoesToItsCluster);
            test("A discovered Token Plan key that is refused says so in Settings until another replaces it", DiscoveredKeyRefusal);
            test("A credentials file unreadable for a moment gives the same account its rows back, and no other", UnreadableFileReturnsRows);
            test("A credentials file unreadable for a moment does not send a refused key again", UnreadableFileKeepsRefusal);
            test("A limitSetting choice gives the same fingerprint in and out of an outage", LimitSettingDuringOutage);
        }

        // ------------------------------------------------------------ fixtures

        /// <summary>A card with both accounts read, whose pay-as-you-go requests then fail with the given status.</summary>
        private sealed class OutageCard
        {
            public DefinedProvider Provider;
            public Recorder Payg, Plan;

            /// <summary>Collects as a refresh in Settings does, and checks that it sends nothing new: no Token Plan
            /// request, and no pay-as-you-go one but the balance a failing service is asked for.</summary>
            public ProviderState Refresh()
            {
                int payg = Sent(Payg), plan = Sent(Plan);
                bool heldBack = !NetworkBackoff.Ready("mimo");
                var state = CollectNetwork(Provider);
                Assert(Sent(Plan) == plan, "The outage sent a Token Plan request.");
                Assert(Sent(Payg) == payg + (heldBack ? 0 : 1), "The outage sent other pay-as-you-go requests: " + (Sent(Payg) - payg));
                return state;
            }
        }

        private static int Sent(Recorder server) { lock (server.Requests) return server.Requests.Count; }

        /// <summary>Runs once with the pay-as-you-go service rate-limited, so held back, and once with it failing.</summary>
        private static void DuringOutages(string plan, bool address, int planRows, Action<OutageCard> run)
        {
            foreach (int failure in new[] { 429, 500 })
            {
                int status = 200;
                using (var payg = new Recorder(PaygAnswer, path => status))
                using (var cluster = new Recorder(Sample))
                    WithKeys(PayAsYouGoKey, plan, address ? cluster.Url + "/v1" : null, () =>
                    {
                        var card = new OutageCard { Provider = Provider(payg.Url), Payg = payg, Plan = cluster };
                        Fetch(card.Provider, Token(card.Provider));
                        AssertRows(Live(card.Provider), planRows, "before the outage");
                        status = failure;
                        Fetch(card.Provider, Token(card.Provider));
                        Assert(NetworkBackoff.Ready("mimo") == (failure != 429), "The fixture did not reach the state of a " + failure + ".");
                        run(card);
                    });
            }
        }

        private static void AssertRows(Usage usage, int plan, string when)
        {
            Assert(usage != null && usage.Windows.Count(w => w.Account == SpendTracker.Scope("mimo", PayAsYouGoKey, "")) == 5,
                "The pay-as-you-go rows are not all there " + when + ".");
            Assert(usage.Windows.Count(IsPlanRow) == plan, "The card has " + usage.Windows.Count(IsPlanRow) + " Token Plan rows instead of " + plan + " " + when + ".");
        }

        private static void AssertOffers(bool plan, bool address, string when)
        {
            lock (DefinedProvider.NeedsExtraKey)
                Assert(DefinedProvider.NeedsExtraKey.Contains("mimo.plan") == plan && DefinedProvider.NeedsExtraKey.Contains("mimo.base") == address,
                    "Settings offers the wrong fields " + when + ": " + string.Join(", ", DefinedProvider.NeedsExtraKey.Where(k => k.StartsWith("mimo.")).ToArray()));
            // A saved field stays on the page whether or not it is offered.
            var texts = SettingsTexts(Definition());
            Assert(texts.Contains("Token Plan key") == (plan || ApiKeys.Has("mimo.plan")) && texts.Contains("Cluster base URL") == (address || ApiKeys.Has("mimo.base")),
                "The Settings page shows other fields than those offered " + when + ".");
        }

        /// <summary>Key discovery in a fixture home alone, in place of the user's own, or of WSL's with wsl.</summary>
        private sealed class Discovery : IDisposable
        {
            private readonly string wslBefore = Probe.WslHomeUp;
            public readonly string AuthFile;

            public Discovery(bool wsl, string auth)
            {
                string home = Home(@".local\share\mimocode\auth.json", auth);
                AuthFile = Path.Combine(home, @".local\share\mimocode\auth.json");
                KeyFinder.TestHome = wsl ? Home() : home;
                Probe.WslHomeUp = wsl ? home : null;
                KeyFinder.Forget();
                Settings.Current.FindKeys = true;
            }

            public void Write(string auth) { File.WriteAllText(AuthFile, auth, new UTF8Encoding(false)); }

            public void Dispose()
            {
                Settings.Current.FindKeys = false;
                KeyFinder.TestHome = null;
                Probe.WslHomeUp = wslBefore;
                KeyFinder.Forget();
            }
        }

        private static string PlanEntry(string cluster, string url)
        {
            return "\"xiaomi-token-plan-" + cluster + "\":{\"type\":\"api\",\"key\":\"" + TokenPlanKey(cluster) + "\",\"metadata\":{\"base_url\":\"" + url + "/v1\"}}";
        }

        private static string Auth(params string[] entries) { return "{" + string.Join(",", entries) + "}"; }

        // ------------------------------------------------------------ Settings fields during an outage

        private static void RemovedAddressDuringOutage()
        {
            DuringOutages(TokenPlanKey("ams"), true, 3, card =>
            {
                ApiKeys.Remove("mimo.base");
                AssertRows(card.Refresh().Usage, 0, "after the address was removed");
                AssertOffers(false, true, "after the address was removed");

                int revision = DefinedProvider.ExtraKeyRevision;
                card.Refresh();
                AssertOffers(false, true, "at the next refresh");
                Assert(DefinedProvider.ExtraKeyRevision == revision, "A refresh that changed nothing rebuilt Settings.");

                // The address entered again is the same account: its rows return, as an earlier reading.
                ApiKeys.Save("mimo.base", card.Plan.Url + "/v1");
                var usage = card.Refresh().Usage;
                AssertRows(usage, 3, "after the address returned");
                Assert(usage.Windows.Where(IsPlanRow).All(w => w.CachedAt.HasValue), "Rows that were not read again look fresh.");
                AssertOffers(false, false, "after the address returned");
            });
        }

        private static void ReplacedThenRemovedKeyDuringOutage()
        {
            DuringOutages(TokenPlanKey("ams"), true, 3, card =>
            {
                ApiKeys.Save("mimo.plan", TokenPlanKey("sgp"));
                AssertRows(card.Refresh().Usage, 0, "after the key was replaced");
                AssertOffers(false, false, "after the key was replaced");

                ApiKeys.Remove("mimo.plan");
                AssertRows(card.Refresh().Usage, 0, "after the new key was removed");
                AssertOffers(true, false, "after the new key was removed");
            });
        }

        private static void KeyWithoutAddressRemovedDuringOutage()
        {
            // Entered before the outage, and read then as incomplete.
            DuringOutages(TokenPlanKey("ams"), false, 0, card =>
            {
                AssertOffers(false, true, "for a key without an address");
                card.Refresh();
                ApiKeys.Remove("mimo.plan");
                card.Refresh();
                AssertOffers(true, false, "after the key without an address was removed");
            });
            // Entered during the outage, so never read.
            DuringOutages(null, false, 0, card =>
            {
                AssertOffers(true, false, "without a key");
                ApiKeys.Save("mimo.plan", TokenPlanKey("ams"));
                card.Refresh();
                AssertOffers(false, true, "for a key entered during the outage");
                ApiKeys.Remove("mimo.plan");
                card.Refresh();
                AssertOffers(true, false, "after that key was removed");
            });
        }

        private static void OutageKeepsRefusalAndPayAsYouGo()
        {
            foreach (int failure in new[] { 429, 500 })
            {
                int status = 200;
                using (var payg = new Recorder(PaygAnswer, path => status))
                using (var plan = new Recorder(Sample, path => 401))
                    WithKeys(PayAsYouGoKey, TokenPlanKey("ams"), plan.Url + "/v1", () =>
                    {
                        var p = Provider(payg.Url);
                        Fetch(p, Token(p));
                        object spend = Spend(p);
                        Assert(spend != null && SaysRefused(SettingsTexts(Definition())), "The fixture did not start with a refused plan key.");

                        status = failure;
                        int revision = DefinedProvider.ExtraKeyRevision;
                        for (int read = 0; read < 3; read++)
                        {
                            var state = CollectNetwork(p);
                            AssertRows(state.Usage, 0, "during a " + failure);
                            Assert(Spend(p) == spend && !state.NeedsLogin && state.Notice == null, "A " + failure + " changed the pay-as-you-go account: " + state.Notice);
                            Assert(SaysRefused(SettingsTexts(Definition())), "A " + failure + " forgot the plan key's refusal.");
                        }
                        Assert(DefinedProvider.ExtraKeyRevision == revision, "An outage rebuilt Settings although nothing changed.");
                        Assert(Sent(plan) == 1, "An outage sent the refused key again.");

                        // The refused key keeps waiting once the service answers again.
                        status = 200;
                        NetworkBackoff.Clear();
                        CollectNetwork(p);
                        Assert(Sent(plan) == 1 && SaysRefused(SettingsTexts(Definition())), "The outage ended the refused key's wait.");
                    });
            }
        }

        // ------------------------------------------------------------ how often keys are looked for

        /// <summary>A periodic collection, as every ten seconds with the details open: no refresh was asked for.</summary>
        private static ProviderState CollectTick(DefinedProvider p)
        {
            typeof(AgentCosts).GetField("scannedAt", Private).SetValue(null, DateTime.Now);
            return p.Collect(new Probe(Settings.Current) { AllowNetwork = true });
        }

        private static void OutageLooksForKeysOncePerInterval()
        {
            foreach (bool wsl in new[] { false, true })
            {
                int status = 200;
                using (var payg = new Recorder(PaygAnswer, path => status))
                using (var plan = new Recorder(Sample))
                    WithKeys(PayAsYouGoKey, null, null, () =>
                    {
                        using (var discovery = new Discovery(wsl, Auth(PlanEntry("ams", plan.Url))))
                        {
                            var p = Provider(payg.Url);
                            Fetch(p, Token(p));
                            AssertRows(Live(p), 3, "with a discovered key");
                            status = 429;
                            CollectNetwork(p);   // The refresh meets the rate limit.
                            CollectNetwork(p);   // Another one finds the service held back, and leaves the read due.

                            int searches = KeyFinder.Searches;
                            discovery.Write("{}");
                            for (int tick = 0; tick < 5; tick++) AssertRows(CollectTick(p).Usage, 3, "before the keys are due");
                            Assert(KeyFinder.Searches == searches, "A held-back card searched for keys at every collection.");

                            AssertRows(CollectNetwork(p).Usage, 0, "after a refresh");
                            Assert(KeyFinder.Searches > searches, "A refresh did not look for the key.");

                            // Without a refresh, the keys are due again when a read would be.
                            discovery.Write(Auth(PlanEntry("ams", plan.Url)));
                            var reconciledAt = typeof(DefinedProvider).GetField("reconciledAt", Private);
                            reconciledAt.SetValue(p, DateTime.Now.AddMinutes(-14));
                            AssertRows(CollectTick(p).Usage, 0, "before the interval has passed");
                            reconciledAt.SetValue(p, DateTime.Now.AddMinutes(-16));
                            AssertRows(CollectTick(p).Usage, 3, "once the interval has passed");
                            Assert(Sent(plan) == 1, "Looking for keys sent a request.");
                        }
                    });
            }
        }

        private static void SlotNoticeSearchesOnlyAfterRefusal()
        {
            using (var plan = new Recorder(Sample, path => 401))
                WithKeys(PayAsYouGoKey, null, null, () =>
                {
                    using (new Discovery(false, Auth(PlanEntry("ams", plan.Url))))
                    {
                        var d = Definition();
                        string description = Json.Str(Json.Obj(Json.Obj(d.Raw, "keys"), "plan"), "description");
                        int searches = KeyFinder.Searches;
                        Assert(DefinedProvider.SlotNotice(d, "plan", false) == description, "A key that was not refused lost its description.");
                        Assert(KeyFinder.Searches == searches, "Drawing Settings searched for a key although none was refused.");

                        var p = Provider(plan.Url);
                        Fetch(p, null);
                        Assert(DefinedProvider.SlotNotice(d, "plan", false).Contains("not accepted"), "The discovered key's refusal was not told.");
                    }
                });
        }

        // ------------------------------------------------------------ discovered keys

        private static void DiscoveredKeyGoesToItsCluster()
        {
            foreach (bool wsl in new[] { false, true })
                using (var payg = new Recorder(PaygAnswer))
                using (var ams = new Recorder(Sample))
                using (var sgp = new Recorder(Sample))
                    WithKeys(PayAsYouGoKey, null, null, () =>
                    {
                        using (var discovery = new Discovery(wsl, Auth(PlanEntry("ams", ams.Url), PlanEntry("sgp", sgp.Url))))
                        {
                            var p = Provider(payg.Url);
                            Fetch(p, Token(p));
                            AssertRows(Live(p), 3, "with a discovered key");
                            Assert(Sent(ams) == 1 && Sent(sgp) == 0, "The first key was not sent to its own cluster alone.");
                            AssertOffers(false, false, "with a discovered key and address");

                            // A key saved in Settings takes the address beside that very key, not beside the first one.
                            ApiKeys.Save("mimo.plan", TokenPlanKey("sgp"));
                            Fetch(p, Token(p));
                            Assert(Sent(ams) == 1 && Sent(sgp) == 1, "The saved key was not sent to its own cluster alone.");
                            ApiKeys.Remove("mimo.plan");

                            // The CLI signs in to the other cluster.
                            discovery.Write(Auth(PlanEntry("sgp", sgp.Url)));
                            Fetch(p, Token(p));
                            Assert(Sent(ams) == 1 && Sent(sgp) == 2, "After a switch the key was not sent to its own cluster alone.");
                            Assert(Live(p).Windows.Where(IsPlanRow).All(w => w.Account == SpendTracker.Scope("mimo", TokenPlanKey("sgp"), "")),
                                "After a switch the rows belong to another account.");
                            lock (ams.Requests) Assert(ams.Requests.All(r => r.Contains(TokenPlanKey("ams")) && !r.Contains(TokenPlanKey("sgp"))), "The ams cluster got another key.");
                            lock (sgp.Requests) Assert(sgp.Requests.All(r => r.Contains(TokenPlanKey("sgp")) && !r.Contains(TokenPlanKey("ams"))), "The sgp cluster got another key.");
                            lock (payg.Requests) Assert(payg.Requests.All(r => !r.Contains("tp-")), "A Token Plan key reached the pay-as-you-go service.");
                        }
                    });
        }

        private static void DiscoveredKeyRefusal()
        {
            int status = 200;
            using (var payg = new Recorder(PaygAnswer, path => status))
            using (var ams = new Recorder(Sample, path => 401))
            using (var sgp = new Recorder(Sample))
                WithKeys(PayAsYouGoKey, null, null, () =>
                {
                    using (var discovery = new Discovery(false, Auth(PlanEntry("ams", ams.Url))))
                    {
                        var p = Provider(payg.Url);
                        Fetch(p, Token(p));
                        AssertRows(Live(p), 0, "after the refusal");
                        Assert(SaysRefused(SettingsTexts(Definition())), "Settings did not say that the discovered key was refused.");
                        AssertOffers(true, false, "after the refusal");

                        // Another key found during an outage has not been refused, and is not sent before the outage ends.
                        status = 429;
                        CollectNetwork(p);
                        Assert(SaysRefused(SettingsTexts(Definition())), "The outage forgot the discovered key's refusal.");
                        discovery.Write(Auth(PlanEntry("sgp", sgp.Url)));
                        CollectNetwork(p);
                        Assert(!SaysRefused(SettingsTexts(Definition())), "Another discovered key inherited the refusal.");
                        AssertOffers(false, false, "after the key was replaced");
                        Assert(Sent(ams) == 1 && Sent(sgp) == 0, "The outage sent a Token Plan request.");

                        status = 200;
                        NetworkBackoff.Clear();
                        AssertRows(CollectNetwork(p).Usage, 3, "after the outage");
                        Assert(Sent(ams) == 1 && Sent(sgp) == 1, "The new key was not read once after the outage.");
                    }
                });
        }

        // ------------------------------------------------------------ files that cannot be read for a moment

        private static void UnreadableFileReturnsRows()
        {
            int status = 200, planStatus = 200;
            using (var payg = new Recorder(PaygAnswer, path => status))
            using (var plan = new Recorder(Sample, path => planStatus))
                WithKeys(PayAsYouGoKey, null, null, () =>
                {
                    using (var discovery = new Discovery(false, Auth(PlanEntry("ams", plan.Url))))
                    {
                        string account = SpendTracker.Scope("mimo", TokenPlanKey("ams"), "");
                        var p = Provider(payg.Url);
                        Fetch(p, Token(p));
                        var readAt = Live(p).Windows.First(IsPlanRow).MeasuredAt;
                        status = 429;
                        CollectNetwork(p);

                        using (new FileStream(discovery.AuthFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                            AssertRows(CollectNetwork(p).Usage, 0, "while the file cannot be read");
                        var rows = CollectNetwork(p).Usage;
                        AssertRows(rows, 3, "once the file can be read again");
                        Assert(rows.Windows.Where(IsPlanRow).All(w => w.Account == account && w.CachedAt.HasValue), "The returned rows look fresh, or belong to another account.");
                        AssertOffers(false, false, "once the file can be read again");

                        // Another account never shows them, and they wait for their own.
                        using (new FileStream(discovery.AuthFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) CollectNetwork(p);
                        discovery.Write(Auth(PlanEntry("sgp", plan.Url)));
                        AssertRows(CollectNetwork(p).Usage, 0, "with another account's key");
                        discovery.Write(Auth(PlanEntry("ams", plan.Url)));
                        AssertRows(CollectNetwork(p).Usage, 3, "with the first account's key again");
                        Assert(Sent(plan) == 1, "Following the file sent a request.");

                        // The same while the pay-as-you-go service answers and only the plan's cluster does not.
                        status = 200;
                        planStatus = 503;
                        NetworkBackoff.Clear();
                        using (new FileStream(discovery.AuthFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        {
                            Fetch(p, Token(p));
                            AssertRows(Live(p), 0, "while the file cannot be read, without an outage");
                        }
                        Fetch(p, Token(p));
                        AssertRows(Live(p), 3, "once the file can be read again, without an outage");
                        Assert(Live(p).Windows.Where(IsPlanRow).All(w => w.Account == account && w.CachedAt == w.MeasuredAt && w.MeasuredAt <= readAt),
                            "The returned rows do not carry the time they were read.");
                    }
                });
        }

        private static void UnreadableFileKeepsRefusal()
        {
            using (var payg = new Recorder(PaygAnswer))
            using (var plan = new Recorder(Sample, path => 401))
                WithKeys(PayAsYouGoKey, null, null, () =>
                {
                    using (var discovery = new Discovery(false, Auth(PlanEntry("ams", plan.Url))))
                    {
                        var p = Provider(payg.Url);
                        Fetch(p, Token(p));
                        using (new FileStream(discovery.AuthFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        {
                            Fetch(p, Token(p));
                            Assert(!SaysRefused(SettingsTexts(Definition())), "A key that is not there was called refused.");
                        }
                        Fetch(p, Token(p));
                        Assert(Sent(plan) == 1, "The refused key was sent again because its file could not be read for a moment.");
                        Assert(SaysRefused(SettingsTexts(Definition())), "The returned key lost its refusal.");

                        // A key entered by hand is tried at once, whatever was said of it before it was removed.
                        discovery.Write("{}");
                        Fetch(p, Token(p));
                        ApiKeys.Save("mimo.plan", TokenPlanKey("ams"));
                        ApiKeys.Save("mimo.base", plan.Url + "/v1");
                        Assert(!SaysRefused(SettingsTexts(Definition())), "A key just entered was called refused before any request.");
                        Fetch(p, Token(p));
                        Assert(Sent(plan) == 2, "A key entered by hand had to wait for an earlier refusal.");
                    }
                });
        }

        // ------------------------------------------------------------ limitSetting

        /// <summary>An account of its own with one row that always shows and one whose limit the user chooses.</summary>
        private const string ChosenLimitDefinition =
            "{\"id\":\"mimo-test-choice\",\"name\":\"Choice\",\"auth\":{\"type\":\"key\"},\"request\":{\"url\":\"{0}/main\"}," +
            "\"more\":[{\"key\":\"own\",\"request\":{\"url\":\"{1}/own\"},\"limits\":[{\"label\":\"Always\",\"percent\":\"p\"},{\"label\":\"Chosen\",\"used\":\"p\",\"limitSetting\":\"choice\"}]}]," +
            "\"limits\":[{\"label\":\"Main\",\"percent\":\"p\"}],\"keys\":{\"own\":{\"label\":\"Own key\",\"ids\":[\"mimo-test-own\"]}}}";

        private static void LimitSettingDuringOutage()
        {
            int status = 200;
            NetworkBackoff.Clear();
            using (new WithoutDiscovery())
            using (var main = new Recorder("{\"p\":10}", path => status))
            using (var own = new Recorder("{\"p\":10}"))
                try
                {
                    ApiKeys.Save("mimo-test-choice", "main-key");
                    ApiKeys.Save("mimo-test-choice.own", "own-key");
                    Settings.Current.SetChoice("mimo-test-choice", "choice", "50");
                    var p = new DefinedProvider(ServiceDefinition.FromJson(ChosenLimitDefinition.Replace("{0}", main.Url).Replace("{1}", own.Url), "test"));
                    Fetch(p, "main-key");
                    Assert(Live(p).Windows.Count == 3, "The fixture did not start with three rows.");
                    status = 429;
                    CollectNetwork(p);
                    Assert(CollectNetwork(p).Usage.Windows.Count == 3, "An unchanged choice dropped the account's rows during an outage.");

                    // The row computed with the old limit must not stand for the new one.
                    Settings.Current.SetChoice("mimo-test-choice", "choice", "800");
                    Assert(CollectNetwork(p).Usage.Windows.Single().Label == "Main", "A changed choice kept the row of the old limit.");
                    Assert(Sent(own) == 1, "The outage sent a request.");

                    status = 200;
                    NetworkBackoff.Clear();
                    var chosen = CollectNetwork(p).Usage.Windows.Single(w => w.Label == "Chosen");
                    Assert(Math.Abs(chosen.Used - 1.25) < 1e-9 && Sent(own) == 2, "The new choice was not read after the outage.");
                }
                finally
                {
                    ApiKeys.Remove("mimo-test-choice");
                    ApiKeys.Remove("mimo-test-choice.own");
                    Settings.Current.SetChoice("mimo-test-choice", "choice", "");
                    NetworkBackoff.Clear();
                    lock (DefinedProvider.NeedsExtraKey) DefinedProvider.NeedsExtraKey.Remove("mimo-test-choice.own");
                }
        }
    }
}
