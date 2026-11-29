using System;

namespace AIMeter
{
    /// <summary>
    /// Modal's spend comes from the Modal CLI's 'billing summary --json' (the control plane is gRPC-only, so the CLI
    /// is the only JSON surface). The answer must give an amount only when the service sent one; costs arrive as USD
    /// decimal strings and must parse as numbers, never as text or booleans. The window is the metered cost against
    /// the monthly allowance, as a percentage bar with the money spent and left; without a budget, the amount is shown without a bar.
    /// </summary>
    internal static class ModalTests
    {
        internal static void Register(Action<string, Action> test)
        {
            test("Modal's billing answer gives one monthly window against the allowance, with its boundaries, note and breakdown", FullAnswer);
            test("A Modal answer without a metered cost is no answer, and a negative one neither", MissingMetered);
            test("A Modal answer that is not JSON gives no answer and never throws", Malformed);
            test("Modal costs arrive as decimal strings or as numbers, and a boolean is no cost", NumberForms);
            test("Usage past the allowance caps the bar at 100 but keeps the real amounts, and without a budget the amount is shown without a bar", Allowance);
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private const string Full = "{\"metered_cost\":\"12.345678901\",\"billed_cost\":\"0.987654321\","
            + "\"adjustments\":{\"credits\":\"-30.000000000\",\"plan\":\"-8.333333333\",\"network_egress_allowance\":\"-0.5\"},"
            + "\"metered_cost_breakdown\":{\"deployed\":\"10.0\",\"ephemeral\":\"1.2\",\"volume\":\"0.3\",\"tokens\":\"0.845678901\"}}";

        private static void FullAnswer()
        {
            var u = ModalProvider.Parse(Full, 30.0);
            Assert(u != null, "A full answer gave no usage.");
            Assert(u.Windows.Count == 1, "The answer gave " + u.Windows.Count + " windows.");
            var w = u.Windows[0];
            Assert(Math.Abs(w.Used - 12.345678901 / 30.0 * 100) < 1e-9, "The percentage of the allowance is wrong: " + w.Used);
            Assert(w.Spent != null && w.Spent.Used == 12.345678901 && w.Spent.Limit == 30.0 && w.Spent.Currency == "USD",
                "The money spent/limit was not set: " + (w.Spent == null ? "null" : w.Spent.Used + "/" + w.Spent.Limit));
            Assert(w.Amount == 12.345678901 && w.AmountUnit == "USD", "The metered amount was not read.");
            Assert(!w.NoBar && w.RightText == null && w.HasPercent, "The bar with its percentage is not shown.");
            Assert(w.StartedAt.HasValue && w.ResetsAt.HasValue && w.ResetsAt.Value > w.StartedAt.Value
                && (w.ResetsAt.Value - w.StartedAt.Value).TotalDays >= 28, "The cycle boundaries are wrong.");
            Assert(u.SpendNote != null && u.SpendNote().Contains("0.99"), "The billed note was not set: " + (u.SpendNote == null ? "null" : u.SpendNote()));
            Assert(w.Detail != null && w.Detail().Contains("credits") && w.Detail().Contains("deployed"), "The detail was not set.");
        }

        private static void MissingMetered()
        {
            Assert(ModalProvider.Parse("{\"billed_cost\":\"1.0\"}", 30.0) == null, "An answer without metered_cost gave a window.");
            Assert(ModalProvider.Parse("{\"metered_cost\":\"-1.0\"}", 30.0) == null, "A negative metered cost gave a window.");
            Assert(ModalProvider.Parse("{\"metered_cost\":null}", 30.0) == null, "A null metered cost gave a window.");
        }

        private static void Malformed()
        {
            Assert(ModalProvider.Parse("not json", 30.0) == null, "Non-JSON gave a window.");
            Assert(ModalProvider.Parse("[1,2]", 30.0) == null, "A JSON array gave a window.");
            Assert(ModalProvider.Parse("", 30.0) == null, "Empty text gave a window.");
            Assert(ModalProvider.Parse(null, 30.0) == null, "Null gave a window.");
        }

        private static void NumberForms()
        {
            var u = ModalProvider.Parse("{\"metered_cost\":7.5,\"billed_cost\":0}", 30.0);
            Assert(u != null && u.Windows[0].Amount == 7.5, "A numeric metered cost was not read.");
            Assert(ModalProvider.Parse("{\"metered_cost\":true}", 30.0) == null, "A boolean metered cost gave a window.");
            Assert(ModalProvider.Parse("{\"metered_cost\":\"high\"}", 30.0) == null, "A text metered cost gave a window.");
        }

        private static void Allowance()
        {
            var over = ModalProvider.Parse("{\"metered_cost\":\"45.5\"}", 30.0);
            Assert(over != null && over.Windows[0].Used == 100, "Usage past the allowance did not cap the bar at 100.");
            Assert(over.Windows[0].Spent.Used == 45.5 && over.Windows[0].Spent.Limit == 30.0, "The real amounts were lost past the allowance.");
            var noBar = ModalProvider.Parse("{\"metered_cost\":\"15\"}", null);
            Assert(noBar != null, "A null allowance with valid metered cost gave no usage.");
            var w = noBar.Windows[0];
            Assert(w.NoBar == true, "A null allowance did not set NoBar.");
            Assert(w.Budget == false, "A null allowance did not set Budget to false.");
            Assert(w.Spent != null && w.Spent.Limit == 0 && w.Spent.Used == 15 && w.Spent.Currency == "USD",
                "A null allowance did not set Spent correctly: " + (w.Spent == null ? "null" : w.Spent.Used + "/" + w.Spent.Limit));
            Assert(w.HasPercent == false, "A null allowance did not set HasPercent to false.");
            Assert(w.Amount == 15 && w.AmountUnit == "USD", "A null allowance did not keep the metered amount.");
        }
    }
}
