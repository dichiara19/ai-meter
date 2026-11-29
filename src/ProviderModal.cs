using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AIMeter
{
    /// <summary>
    /// Modal (modal.com): the workspace's metered and billed cost of the current monthly billing cycle, against the
    /// monthly allowance. Modal's control plane is gRPC-only (api.modal.com answers 415 to every non-gRPC request;
    /// there is no GraphQL and no REST transcoding in modal_proto/api.proto), so the only JSON surface is the
    /// installed Modal CLI: 'modal billing summary --json', which signs in with its own credentials in
    /// ~\.modal.toml — AI Meter never reads or sends them. A workspace budget exists only per environment in the
    /// dashboard's own gRPC call (EnvironmentGetBudget) and in no CLI output, so the allowance shown is the Starter
    /// plan's $30 of monthly credits unless the user sets a monthly budget for "modal" in Settings
    /// ("Budgets":{"modal":"&lt;amount&gt;|month"} in settings.json).
    /// </summary>
    internal sealed class ModalProvider : Provider
    {
        /// <summary>The Starter plan's monthly credit allowance in USD; Team and Enterprise differ, and override it with a monthly budget.</summary>
        internal const double DefaultMonthlyAllowanceUsd = 30.0;

        private Usage live;
        private bool cliMissing;
        private bool notSignedIn;
        private DateTime fetchedAt = DateTime.MinValue;

        public override string Id { get { return "modal"; } }

        public override bool Enabled(Settings s) { return s.ModalEnabled; }

        /// <summary>The Modal CLI on the PATH: pip's entry point on Windows is modal.exe. The system (machine) PATH is checked too, read live from the registry, so the CLI is found right after it is added there, without restarting this app.</summary>
        internal static string CliPath()
        {
            return OnAnyPath("modal.exe") ?? OnAnyPath("modal.cmd") ?? OnAnyPath("modal");
        }

        /// <summary>Python on the PATH, for installs that only expose the CLI as 'python -m modal'.</summary>
        internal static string PythonPath()
        {
            return OnAnyPath("python.exe") ?? OnAnyPath("python");
        }

        /// <summary>The program on the process, user or system (machine) PATH.</summary>
        private static string OnAnyPath(string exe)
        {
            return ServiceDefinition.OnPath(exe) ?? ServiceDefinition.OnPath(exe, EnvironmentVariableTarget.Machine);
        }

        /// <summary>Modal CLI installed, or a token configured in ~\.modal.toml or the environment.</summary>
        public static bool Detected()
        {
            return CliPath() != null
                || (PythonPath() != null && File.Exists(Path.Combine(Probe.Home, ".modal.toml")))
                || File.Exists(Path.Combine(Probe.Home, ".modal.toml"))
                || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MODAL_TOKEN_ID"));
        }

        public override void InvalidateNetwork() { fetchedAt = DateTime.MinValue; }

        public override ProviderState Collect(Probe p)
        {
            var st = new ProviderState { Id = "modal", Name = "Modal" };
            double interval = p.SavingPower ? 30 : 10;
            if ((DateTime.Now - fetchedAt).TotalMinutes >= interval)
            {
                fetchedAt = DateTime.Now;
                Refresh();
            }
            if (live != null) st.Usage = (DateTime.Now - live.At).TotalMinutes > interval + 2 ? live.AsCache() : live;
            if (cliMissing) st.Notice = L.T("Install the Modal CLI to see your Modal usage");
            else if (notSignedIn) st.Notice = L.T("Run 'modal setup' in the Modal CLI to sign in and see your Modal usage");
            return st;
        }

        /// <summary>Runs the CLI once; its own credentials answer, AI Meter's none. Without a console script on the PATH the module form 'python -m modal' is used.</summary>
        internal void Refresh()
        {
            string exe = CliPath(), args = "billing summary --json";
            if (exe == null)
            {
                exe = PythonPath();
                args = "-m modal billing summary --json";
            }
            if (exe == null) { cliMissing = true; return; }
            cliMissing = false;
            notSignedIn = !File.Exists(Path.Combine(Probe.Home, ".modal.toml"))
                && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MODAL_TOKEN_ID"));
            string json = Probe.Run(exe, args, 30000, Encoding.UTF8);
            var fresh = json == null ? null : Parse(json, Allowance());
            if (fresh != null) live = fresh;
        }

        /// <summary>The monthly allowance in USD: the user's monthly budget for "modal" when one is set, else the Starter default.</summary>
        internal static double Allowance()
        {
            double amount; string period;
            if (SpendTracker.Budget(Settings.Current, "modal", out amount, out period) && period == "month" && amount > 0)
                return amount;
            return DefaultMonthlyAllowanceUsd;
        }

        /// <summary>
        /// The CLI's answer for the current cycle: metered_cost (gross) and billed_cost (net after adjustments) as
        /// USD decimal strings, the adjustments map (credits, plan, reservations, egress allowance; discounts are
        /// negative) and the metered_cost_breakdown by resource. The window is the metered cost against the monthly
        /// allowance, as a percentage bar with the money spent and left. No value is invented: without a metered cost
        /// there is no answer. The cycle is a UTC calendar month, as the SDK computes it client-side.
        /// </summary>
        internal static Usage Parse(string json, double allowanceUsd)
        {
            var doc = Json.Parse(json);
            double? metered = Number(doc, "metered_cost");
            if (!metered.HasValue || metered.Value < 0) return null;
            if (!(allowanceUsd > 0) || double.IsNaN(allowanceUsd) || double.IsInfinity(allowanceUsd)) allowanceUsd = DefaultMonthlyAllowanceUsd;
            double? billed = Number(doc, "billed_cost");
            var money = new Money { Currency = "USD" };

            var utc = DateTime.UtcNow;
            DateTime startUtc = new DateTime(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var w = new UsageWindow
            {
                Label = "Monthly usage",
                Short = "$",
                Budget = true,
                Used = Math.Max(0, Math.Min(100, metered.Value / allowanceUsd * 100)),
                Spent = new Money { Used = metered.Value, Limit = allowanceUsd, Currency = "USD" },
                Amount = metered.Value,
                AmountUnit = "USD",
                StartedAt = startUtc.ToLocalTime(),
                ResetsAt = startUtc.AddMonths(1).ToLocalTime(),
            };

            var detail = new List<string>();
            var breakdown = Json.Obj(doc, "metered_cost_breakdown");
            if (breakdown != null)
                foreach (var kv in breakdown)
                {
                    double? v = Number(breakdown, kv.Key);
                    if (v.HasValue) detail.Add(kv.Key + ": " + money.Format(v.Value));
                }
            var adjustments = Json.Obj(doc, "adjustments");
            if (adjustments != null)
                foreach (var kv in adjustments)
                {
                    double? v = Number(adjustments, kv.Key);
                    if (v.HasValue) detail.Add(kv.Key + ": " + money.Format(v.Value));
                }
            if (detail.Count > 0)
            {
                string[] lines = detail.ToArray();
                w.Detail = () => string.Join("\n", lines);
            }

            var u = new Usage { Source = "live", At = DateTime.Now };
            u.Windows.Add(w);
            if (billed.HasValue) u.SpendNote = () => L.F("Billed this cycle after credits and adjustments: {0}", money.Format(billed.Value));
            return u;
        }

        /// <summary>A value the service sent as a JSON number or decimal string: not a boolean, which Json.Num would read as 0 or 1.</summary>
        private static double? Number(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v is bool) return null;
            return Json.Num(d, key);
        }
    }
}
