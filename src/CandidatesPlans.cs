using System;
using System.Collections.Generic;
using System.Linq;

namespace AIMeter
{
    /// <summary>
    /// Candidates on subscription plans (ADR 0003): Claude Code on the Claude plan, Codex on the ChatGPT plan and
    /// Antigravity CLI on a Google AI plan, drawing
    /// on room the plan's windows already pay for. They are offered only when the request asks for them (include_plan),
    /// the user allowed that plan in Settings, the coordinator said which service it runs on and it is another one, and
    /// a fresh reading shows the plan signed in, on the account the agent itself uses, with no paid usage beyond it and
    /// room above the user's reserve in every window. Anything unknown excludes the plan, with the reason: room is never assumed.
    ///
    /// Free candidates come first and plans are the fallback; among plans, one whose room is about to be lost (a 5-hour
    /// window resetting within the hour, or a weekly one within a day) comes first (PlanTier).
    ///
    /// Whatever the request asks for, PlanStates says how much room every plan has and what keeps a task from it, so a
    /// coordinator can tell the user. Seeing a plan never makes it a candidate.
    /// </summary>
    internal static partial class Candidates
    {
        /// <summary>The share of a window kept for the user when Settings name none, in percent.</summary>
        public const int DefaultReserveFiveHours = 40, DefaultReserveWeek = 25;
        /// <summary>A plan reading older than this tells nothing about the room now.</summary>
        public static readonly TimeSpan PlanReadingMaxAge = TimeSpan.FromMinutes(15);
        /// <summary>Room left this close to a window's reset is about to be lost: such a plan comes before other plans.</summary>
        public static readonly TimeSpan ExpiringFiveHours = TimeSpan.FromHours(1), ExpiringWeek = TimeSpan.FromDays(1);

        /// <summary>The kind of cost of a plan candidate, as list_candidates reports it.</summary>
        public const string IncludedInPlan = "included_in_plan";

        /// <summary>
        /// The sign-in methods that show a plan: Claude's usage endpoint ("plan"), Codex's account/read ("chatgpt"),
        /// Antigravity's loadCodeAssist showing a consumer Google account ("google_ai").
        /// </summary>
        private static readonly string[] PlanSignIns = { "plan", "chatgpt", AntigravityProvider.GoogleAiSignIn };

        /// <summary>The pool of a plan's delegated tasks: one task at a time per plan.</summary>
        public static string PlanPool(string service) { return service + ":plan"; }

        /// <summary>The key of a reserve in Settings.DelegationReserves: "service|5h" or "service|7d".</summary>
        public static string ReserveKey(string service, string window) { return service + "|" + window; }

        /// <summary>The reserve the user keeps in a plan window, in percent: their setting, or the default.</summary>
        public static int ReserveOf(IDictionary<string, int> reserves, string service, string window)
        {
            int value;
            if (reserves != null && reserves.TryGetValue(ReserveKey(service, window), out value)) return Math.Max(0, Math.Min(100, value));
            return window == UsageWindow.ShortFiveHours ? DefaultReserveFiveHours : DefaultReserveWeek;
        }

        /// <summary>
        /// An agent's access to a plan: the service and the agent's place, with an opaque id like a key's. There is no key
        /// to hash: the agent uses its own sign-in, from which AI Meter keeps only an opaque key of the account (PlanAccountIn).
        /// </summary>
        internal static RuntimeAccess PlanAccess(string service, string runtime, string where, string distro)
        {
            var access = Access(service, runtime, where, "plan\n" + runtime + "\n" + where + "\n" + distro);
            access.Plan = true;
            access.Provider = service;
            access.Distro = distro;
            return access;
        }

        /// <summary>
        /// The account a plan's agent is signed in to under a home folder, as an opaque key equal to the PlanAccount of a
        /// reading of the same account. Null when it is signed out, when its sign-in cannot be read or names no account,
        /// and for a service AI Meter cannot tell accounts of: the plan is then left out.
        /// </summary>
        internal static string PlanAccountIn(string service, string home)
        {
            switch (service)
            {
                case "claude": return ClaudeProvider.AccountIn(home);
                case "openai": return CodexProvider.AccountIn(home);
                case "antigravity": return AntigravityProvider.AccountIn(home);
                default: return null;
            }
        }

        /// <summary>
        /// The models a plan agent offers, most suitable first: those its definition lists, or else its own model list
        /// (Codex's cache of the models its sign-in offers). Each has the plan's cost status, never a price.
        /// </summary>
        internal static List<FreeModel> PlanModels(RuntimeKind kind, RuntimeAccess access)
        {
            if (kind.Plan.Models.Count > 0)
                return kind.Plan.Models.Select(m => new FreeModel { Id = m.Id, Name = m.Id, Tools = true, Context = m.Context, MaxOutput = m.MaxOutput, Free = PlanStatus }).ToList();
            return AgentModels.All(access).Select(m => new FreeModel { Id = m.Id, Name = m.Name ?? m.Id, Tools = true, Context = m.Context, Free = PlanStatus }).ToList();
        }

        internal static readonly FreeStatus PlanStatus = new FreeStatus { Status = IncludedInPlan, Kind = "plan", Source = "subscription" };

        /// <summary>
        /// Add the plan candidates of every agent with a plan, or the reason each plan's models are left out. An agent not
        /// set up anywhere adds nothing: runtimes.unsupported says why, when it was found.
        /// </summary>
        private static void SelectPlans(Snapshot snap, RuntimeScan runtimes, Requirements req, DateTime now, LeaseBook leases, Selection result)
        {
            foreach (var kind in Kinds.Where(k => k.Plan != null))
            {
                string service = kind.Plan.Service;
                if (req.Service != null && !string.Equals(service, req.Service, StringComparison.OrdinalIgnoreCase)) continue;
                var access = PlanPlaces(runtimes, kind);
                if (access.Count == 0) continue;
                var models = PlanModels(kind, access);
                if (models.Count == 0)
                {
                    result.Exclude(service, kind.Id, "plan_models_unknown", null);
                    continue;
                }
                string reason = PlanGate(service, req);
                if (reason != null)
                {
                    foreach (var m in models) result.Exclude(service, m.Id, reason, null);
                    continue;
                }
                var provider = snap.Providers.FirstOrDefault(p => p.Id == service);
                for (int i = 0; i < models.Count; i++)
                {
                    // The same needs as free models, with the same reasons: a limit nobody states fails a stated need.
                    string need = Needs(models[i], req);
                    if (need != null)
                    {
                        result.Exclude(service, models[i].Id, need, null);
                        continue;
                    }
                    var blocked = new List<PoolRoom>();
                    foreach (var a in access)
                    {
                        PlanRoom plan;
                        var room = PlanRoomOf(provider, a, models[i].Id, req.Reserves, now, leases, out plan);
                        if (room.Blocking != null)
                        {
                            blocked.Add(room);
                            continue;
                        }
                        plan.ModelOrder = i;
                        result.Chosen.Add(new Candidate { Provider = provider, Model = models[i], Access = a, Room = room, Pool = PlanPool(service), Plan = plan });
                    }
                    // Left out only when no place can take a task on it.
                    if (blocked.Count < access.Count) continue;
                    var opensFirst = FirstToOpen(blocked);
                    result.Exclude(service, models[i].Id, opensFirst.Blocking, opensFirst.Until);
                }
            }
        }

        /// <summary>
        /// How every plan stands now, asked for or not (list_candidates' plans): its windows with the user's reserve, the
        /// models its agent offers, and what keeps a task from it, or null when nothing does but the user's agreement. A
        /// plan is listed when AI Meter reads its service or found its agent. Its windows are given even when a task may
        /// not use it, the coordinator's own plan included, since how full that is may be the reason to delegate.
        /// </summary>
        internal static List<PlanState> PlanStates(Snapshot snap, RuntimeScan runtimes, Requirements req, DateTime now, LeaseBook leases)
        {
            var states = new List<PlanState>();
            foreach (var kind in Kinds.Where(k => k.Plan != null))
            {
                string service = kind.Plan.Service;
                if (req.Service != null && !string.Equals(service, req.Service, StringComparison.OrdinalIgnoreCase)) continue;
                var provider = snap.Providers.FirstOrDefault(p => p.Id == service);
                var access = PlanPlaces(runtimes, kind);
                var unusable = runtimes.Unsupported.FirstOrDefault(u => u.Runtime == kind.Id);
                if (provider == null && access.Count == 0 && unusable == null) continue;

                var state = new PlanState { Service = service, Runtime = kind.Id };
                state.Places.AddRange(access);
                state.Models.AddRange(PlanModels(kind, access).Select(m => m.Id));
                if (provider != null && provider.Usage != null)
                {
                    state.ReadAt = provider.Usage.At;
                    state.Windows.AddRange(PlanWindows(provider.Usage, service, null, req.Reserves));
                }
                // The coordinator's own plan first: nothing the user could change makes it worth a task.
                if (IsCoordinators(service, req)) state.Reason = "same_plan_as_coordinator";
                else if (access.Count == 0) state.Reason = unusable == null ? "no_runtime" : unusable.Reason;
                else if (state.Models.Count == 0) state.Reason = "plan_models_unknown";
                else state.Reason = PlanRefusal(service, req);
                if (state.Reason == null)
                {
                    var rooms = new List<PoolRoom>();
                    foreach (var model in state.Models)
                        foreach (var a in access)
                        {
                            PlanRoom plan;
                            rooms.Add(PlanRoomOf(provider, a, model, req.Reserves, now, leases, out plan));
                            state.Expiring |= plan.Expiring;
                        }
                    // One model with room in one place is enough; without any, the plan opens again with the first that does.
                    var blocked = rooms.Any(r => r.Blocking == null) ? null : FirstToOpen(rooms);
                    if (blocked != null) { state.Reason = blocked.Blocking; state.Until = blocked.Until; }
                }
                states.Add(state);
            }
            return states;
        }

        /// <summary>Of rooms that are all blocked, the one that opens again first; one with no known time comes last.</summary>
        private static PoolRoom FirstToOpen(IEnumerable<PoolRoom> blocked) { return blocked.OrderBy(r => r.Until ?? DateTime.MaxValue).First(); }

        /// <summary>The places a plan's agent can run in, in a fixed order.</summary>
        private static List<RuntimeAccess> PlanPlaces(RuntimeScan runtimes, RuntimeKind kind)
        {
            return runtimes.Access.Where(a => a.Plan && a.Runtime == kind.Id).OrderBy(a => a.Where, StringComparer.Ordinal).ThenBy(a => a.Distro, StringComparer.Ordinal).ToList();
        }

        /// <summary>The plan's models from the first place whose agent has a list; empty when none has.</summary>
        private static List<FreeModel> PlanModels(RuntimeKind kind, List<RuntimeAccess> places)
        {
            return places.Select(a => PlanModels(kind, a)).FirstOrDefault(l => l.Count > 0) ?? new List<FreeModel>();
        }

        /// <summary>Why a request may not use a plan at all, before its windows are looked at; null when it may.</summary>
        internal static string PlanGate(string service, Requirements req)
        {
            return req.Plan ? PlanRefusal(service, req) : "plan_not_requested";
        }

        /// <summary>What a coordinator says when it runs on no service AI Meter knows: none of the plans is its own.</summary>
        internal const string OtherCoordinator = "other";

        /// <summary>
        /// The service a coordinator runs on, from the name it gave, or null when that names nothing AI Meter knows: a
        /// mistyped name must not pass for a coordinator without a plan and be offered its own. Known are a service's id or
        /// name ("ChatGPT" for openai), an agent's id or name, meaning the plan that agent runs on ("codex") or, for one
        /// without a plan, none (OtherCoordinator), and OtherCoordinator itself.
        /// </summary>
        internal static string CoordinatorService(string named)
        {
            string name = (named ?? "").Trim();
            Func<string, bool> isNamed = known => string.Equals(known, name, StringComparison.OrdinalIgnoreCase);
            if (isNamed("")) return null;
            if (isNamed(OtherCoordinator)) return OtherCoordinator;
            var agent = Agents.All.FirstOrDefault(a => isNamed(a.Id) || isNamed(a.Name));
            if (agent != null && agent.Plan != null) return agent.Plan.Service;
            string service = Definitions.Reserved.Concat(Definitions.All.Select(d => d.Id)).FirstOrDefault(id => isNamed(id) || isNamed(HistoryVisuals.ProviderName(id)));
            return service ?? (agent == null ? null : OtherCoordinator);
        }

        /// <summary>Whether the coordinator runs on this service, so that a task on its plan would save nothing.</summary>
        private static bool IsCoordinators(string service, Requirements req) { return CoordinatorService(req.Coordinator) == service; }

        /// <summary>What keeps a plan from any task, whether or not this request asks for plans; null when nothing does.</summary>
        private static string PlanRefusal(string service, Requirements req)
        {
            if (req.PlansAllowed == null || !req.PlansAllowed.Contains(service)) return "plan_off_in_settings";
            if (CoordinatorService(req.Coordinator) == null) return "coordinator_unknown";
            if (IsCoordinators(service, req)) return "same_plan_as_coordinator";
            return null;
        }

        /// <summary>
        /// The room a plan has now for a task on a model by one agent (access), and its windows (plan). Blocked when the
        /// reading is missing or older than PlanReadingMaxAge (plan_usage_unknown), does not show a plan sign-in
        /// (plan_sign_in_not_confirmed), is not known to be of the account the agent itself is signed in to
        /// (plan_account_not_confirmed: another account has other windows, and may have paid usage on),
        /// paid usage beyond the plan is on (plan_extra_usage_on for Claude, plan_credits_on for Codex), or a window is at
        /// or below the user's reserve (plan_reserve, until that window resets). The windows are the 5-hour one, the
        /// weekly one, and those of the model when the plan has them; the tightest above its reserve binds. A reading
        /// with independent quota groups (Usage.QuotaGroups, Antigravity) gives a model only its own group's windows, and
        /// a model no group covers has no known room. One task at a time per plan, and the pool's leases and rate limits
        /// apply as for free pools.
        ///
        /// Antigravity's AI credits do not block it: its reading names the credit type a plan may use, not a balance,
        /// and whether overage is on is a setting of the CLI, not of the account. Its dispatch turns them off for every
        /// task (useG1Credits false in --settings), as Codex's forced_login_method keeps out an API key; when the user's
        /// own setting is on, the candidate only carries a warning (Dispatch.PlanOverage).
        /// </summary>
        internal static PoolRoom PlanRoomOf(ProviderState provider, RuntimeAccess access, string model, IDictionary<string, int> reserves, DateTime now,
            LeaseBook leases, out PlanRoom plan)
        {
            string service = access.Service;
            plan = new PlanRoom { Service = service };
            var room = new PoolRoom { MaxNewJobs = 1 };
            var u = provider == null ? null : provider.Usage;
            if (u == null || now - u.At > PlanReadingMaxAge) return Block(room, "plan_usage_unknown");
            if (u.SignIn == null || !PlanSignIns.Contains(u.SignIn)) return Block(room, "plan_sign_in_not_confirmed");
            if (u.PlanAccount == null || u.PlanAccount != access.PlanAccount) return Block(room, "plan_account_not_confirmed");
            if (u.ExtraActive) return Block(room, "plan_extra_usage_on");
            if (u.CreditsAvailable) return Block(room, "plan_credits_on");
            plan.ReadAt = u.At;

            plan.Windows.AddRange(PlanWindows(u, service, model, reserves));
            // A plan-wide window must be known; with quota groups, a window of the model's own group.
            if (u.QuotaGroups ? plan.Windows.Count == 0 : !plan.Windows.Any(w => w.Model == null)) return Block(room, "plan_usage_unknown");

            var below = plan.Windows.Where(w => w.RemainingPercent <= w.ReservePercent).ToList();
            if (below.Count > 0)
            {
                // The plan opens again only once every window below its reserve has reset: the latest of those resets.
                var resets = below.Where(w => w.ResetsAt.HasValue).Select(w => w.ResetsAt.Value).ToList();
                room.Metric = below.OrderBy(w => w.RemainingPercent - w.ReservePercent).First().Name;
                return Block(room, "plan_reserve", resets.Count == below.Count ? resets.Max() : (DateTime?)null);
            }
            plan.Binding = plan.Windows.OrderBy(w => w.Above).ThenBy(w => w.Name, StringComparer.Ordinal).First();
            room.Ratio = plan.Binding.Above;
            room.BindingMetric = plan.Binding.Name;
            plan.Expiring = plan.Windows.Any(w => w.ResetsAt.HasValue && w.ResetsAt.Value > now &&
                w.ResetsAt.Value - now <= (w.Window == UsageWindow.ShortFiveHours ? ExpiringFiveHours : ExpiringWeek));
            if (leases != null) ApplyLeases(room, leases, PlanPool(service), now);
            return room;
        }

        /// <summary>The windows a task on a model draws on, or, without a model, every window of the plan, each with the user's reserve.</summary>
        private static IEnumerable<PlanWindow> PlanWindows(Usage u, string service, string model, IDictionary<string, int> reserves)
        {
            foreach (var w in u.Windows.Where(x => x.HasPercent && x.Spent == null && !x.Hidden))
            {
                bool drawnOn = u.QuotaGroups ? model == null || InGroup(w.Suffix, model) : PlanWide(w) || (w.Short == "m" && (model == null || ForModel(w.Suffix, model)));
                if (!drawnOn) continue;
                string kind = WindowOf(w) ?? UsageWindow.ShortWeek;
                yield return new PlanWindow
                {
                    Window = kind, Model = ModelsOf(u, w), RemainingPercent = w.Remaining, ReservePercent = ReserveOf(reserves, service, kind), ResetsAt = w.ResetsAt,
                };
            }
        }

        /// <summary>Whether a window is one of the account's main ones, "5h" or "7d", rather than one kept for some models.</summary>
        private static bool PlanWide(UsageWindow w) { return w.Short == UsageWindow.ShortFiveHours || w.Short == UsageWindow.ShortWeek; }

        /// <summary>
        /// The plan window a usage window is, "5h" or "7d", by its kind or its length; null for any other length. With
        /// ModelsOf, it names the same window in a plan candidate, a lease and get_limits, so a plugin can compare them.
        /// </summary>
        internal static string WindowOf(UsageWindow w)
        {
            if (PlanWide(w)) return w.Short;
            var length = w.Length;
            if (!length.HasValue) return null;
            return length.Value <= TimeSpan.FromHours(5) ? UsageWindow.ShortFiveHours : Math.Abs((length.Value - TimeSpan.FromDays(7)).TotalDays) < 1 ? UsageWindow.ShortWeek : null;
        }

        /// <summary>The models a window covers, as the service names them: null for a window that covers all of them.</summary>
        internal static string ModelsOf(Usage u, UsageWindow w) { return PlanWide(w) && !u.QuotaGroups ? null : w.Suffix; }

        private static PoolRoom Block(PoolRoom room, string reason, DateTime? until = null)
        {
            room.Blocking = reason;
            room.Until = until;
            room.MaxNewJobs = 0;
            return room;
        }

        /// <summary>
        /// Whether a window kept for a group of models covers this model: Claude names them ("Opus", "Sonnet"), Codex by
        /// limit name ("GPT-5.3-Codex-Spark"); either may name the model by its family or in full.
        /// </summary>
        internal static bool ForModel(string suffix, string model)
        {
            if (string.IsNullOrEmpty(suffix) || string.IsNullOrEmpty(model)) return false;
            string s = suffix.Replace(' ', '-').ToLowerInvariant(), m = model.ToLowerInvariant();
            return s.Contains(m) || m.Contains(s);
        }

        /// <summary>
        /// Whether a quota group covers a model, by the model families it names: "Gemini" covers gemini-… models,
        /// "Claude + GPT" claude-… and gpt-… ones. A group that names none of the model's family leaves it out.
        /// </summary>
        internal static bool InGroup(string group, string model)
        {
            if (string.IsNullOrEmpty(group) || string.IsNullOrEmpty(model)) return false;
            string m = model.ToLowerInvariant();
            return group.Split('+').Select(f => f.Trim().Replace(' ', '-').ToLowerInvariant()).Any(f => f.Length > 0 && m.StartsWith(f, StringComparison.Ordinal));
        }

        /// <summary>
        /// Where a candidate stands against the others before any other key but locality: 0 for a free model, 1 for a plan
        /// whose room is about to be lost, 2 for any other plan. Free models come first and plans are the fallback, the one
        /// about to lose its room before the others (the maintainer's order of 2026-12-21, ADR 0007 decision 5, which
        /// amends ADR 0003 decision 5).
        /// </summary>
        private static int PlanTier(Candidate c, DateTime now)
        {
            return c.Plan == null ? 0 : c.Plan.Expiring ? 1 : 2;
        }
    }

    /// <summary>A plan's windows as a candidate draws on them (Candidates.PlanRoomOf).</summary>
    internal sealed class PlanRoom
    {
        public string Service;
        public DateTime ReadAt;
        public readonly List<PlanWindow> Windows = new List<PlanWindow>();
        /// <summary>The window with the least room above its reserve: the one a task draws the plan down to.</summary>
        public PlanWindow Binding;
        /// <summary>A window resets soon with room above its reserve: the room is about to be lost.</summary>
        public bool Expiring;
        /// <summary>The model's place in the plan's own list, most suitable first.</summary>
        public int ModelOrder;
    }

    /// <summary>How a whole plan stands now, whatever a request asked for (Candidates.PlanStates).</summary>
    internal sealed class PlanState
    {
        public string Service, Runtime;
        /// <summary>Where its agent can run; empty when it cannot run anywhere here.</summary>
        public readonly List<RuntimeAccess> Places = new List<RuntimeAccess>();
        public readonly List<string> Models = new List<string>();
        /// <summary>Every window of the plan, those of some models only included; empty when AI Meter has no reading.</summary>
        public readonly List<PlanWindow> Windows = new List<PlanWindow>();
        public DateTime? ReadAt;
        /// <summary>What keeps a task from the plan, and until when if known; null when only the user's agreement is needed.</summary>
        public string Reason;
        public DateTime? Until;
        /// <summary>A model's room is about to be lost at a reset (PlanRoom.Expiring).</summary>
        public bool Expiring;
    }

    /// <summary>One window of a plan: "5h" or "7d", for every model (Model null) or for the models it names.</summary>
    internal sealed class PlanWindow
    {
        public string Window, Model;
        public double RemainingPercent;
        public int ReservePercent;
        public DateTime? ResetsAt;

        /// <summary>"5h", "7d", or with the models it covers: "7d Opus".</summary>
        public string Name { get { return Model == null ? Window : Window + " " + Model; } }

        /// <summary>The share of the room above the reserve that is left, from 0 to 1.</summary>
        public double Above { get { return ReservePercent >= 100 ? 0 : Math.Max(0, (RemainingPercent - ReservePercent) / (100.0 - ReservePercent)); } }
    }
}
