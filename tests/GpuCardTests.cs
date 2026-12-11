using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AIMeter
{
    /// <summary>
    /// PCs with several graphics cards (an integrated and a discrete one): the video memory row shows one card, and
    /// its usage, total and models' part all belong to that card.
    /// </summary>
    internal static class GpuCardTests
    {
        internal static void Register(Action<string, Action> test)
        {
            test("A GPU counter instance names its card by LUID and physical index", CardKeys);
            test("Each card counts only its own usage and processes, and only cards DXGI lists are kept", SeparateCards);
            test("The card shown is the one with the models, otherwise the largest, and its models' part is its own", CardShown);
            test("Models sharing a server's port share its processes, so they are placed on its card together", SharedPort);
            test("A card the counters do not list, or no counters at all, keeps the card with its memory", CardsWithoutCounters);
            test("DXGI lists hardware cards by the LUID the counters use", LiveCards);
        }

        private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }

        private const string Integrated = "LUID_0X00000000_0X00016AC1", Discrete = "LUID_0X00000000_0X00019EB7";
        private const long Gb = 1L << 30;

        private static GpuMemory.Sample Sample(string instance, long value, uint status = 0)
        {
            return new GpuMemory.Sample { Instance = instance, Value = value, Status = status };
        }

        private static void CardKeys()
        {
            Assert(GpuMemory.CardKey("pid_1234_luid_0x00000000_0x00016ac1_phys_0") == Integrated + "_PHYS_0", "A process instance did not give its card.");
            Assert(GpuMemory.CardKey("pid_1234_luid_0x00000000_0x00016AC1_phys_0#1") == Integrated + "_PHYS_0", "A repeated instance gave another card.");
            Assert(GpuMemory.CardKey("luid_0x00000000_0x00019EB7_phys_1") == Discrete + "_PHYS_1", "A linked card's index was lost.");
            Assert(GpuMemory.CardKey("pid_1234") == null && GpuMemory.CardKey("luid_0x0_0x1_phys_") == null && GpuMemory.CardKey(null) == null, "An instance without a card gave one.");
        }

        /// <summary>
        /// The issue's PC: an integrated card with 2 GB and a discrete one with 8 GB. A model (process 10) uses 4 GB of
        /// the discrete card; other programs (20 and the desktop, 30) use the integrated one. A third counter instance
        /// belongs to an adapter DXGI does not list.
        /// </summary>
        private static List<GpuCard> HybridLaptop(long discreteModel = 4 * Gb, long integratedApps = 1 * Gb)
        {
            var adapters = new[]
            {
                new GpuMemory.DxgiCard { Luid = Integrated, Name = "Integrated", Total = 2 * Gb },
                new GpuMemory.DxgiCard { Luid = Discrete, Name = "Discrete", Total = 8 * Gb },
            };
            var processes = new List<GpuMemory.Sample>
            {
                Sample("pid_10_luid_0x00000000_0x00019EB7_phys_0", discreteModel),
                Sample("pid_20_luid_0x00000000_0x00016AC1_phys_0", integratedApps),
                Sample("pid_30_luid_0x00000000_0x00016AC1_phys_0", Gb / 4),
                Sample("pid_30_luid_0x00000000_0x00019EB7_phys_0", Gb / 8),
                Sample("pid_40_luid_0x00000000_0x0001700C_phys_0", 3 * Gb),
            };
            var adapterSamples = new List<GpuMemory.Sample>
            {
                Sample("luid_0x00000000_0x00016AC1_phys_0", integratedApps + Gb / 4),
                Sample("luid_0x00000000_0x00019EB7_phys_0", discreteModel + Gb / 8),
                Sample("luid_0x00000000_0x0001700C_phys_0", 3 * Gb),
            };
            return GpuMemory.Cards(adapters, processes, adapterSamples);
        }

        private static void SeparateCards()
        {
            var cards = HybridLaptop();
            Assert(cards.Count == 2 && cards.All(c => c.Separate), "Cards DXGI does not list were kept, or listed ones were lost: " + cards.Count + ".");
            var integrated = cards.Single(c => c.Name == "Integrated");
            var discrete = cards.Single(c => c.Name == "Discrete");
            Assert(discrete.Total == 8 * Gb && discrete.Used == 4 * Gb + Gb / 8, "The discrete card's usage or total came from another card.");
            Assert(integrated.Total == 2 * Gb && integrated.Used == Gb + Gb / 4, "The integrated card's usage or total came from another card.");
            Assert(discrete.UsageOf(new uint[] { 10, 30 }) == 4 * Gb + Gb / 8 && integrated.UsageOf(new uint[] { 10 }) == 0, "A process's memory on one card was counted on the other.");

            // Without its own usage counter, a card counts its processes.
            var withoutCounter = GpuMemory.Cards(new[] { new GpuMemory.DxgiCard { Luid = Discrete, Name = "Discrete", Total = 8 * Gb } },
                new List<GpuMemory.Sample> { Sample("pid_10_luid_0x00000000_0x00019EB7_phys_0", 3 * Gb) },
                new List<GpuMemory.Sample> { Sample("luid_0x00000000_0x00019EB7_phys_0", 0, 0xC0000BBA) });
            Assert(withoutCounter.Single().Used == 3 * Gb, "An invalid usage counter hid the processes' sum.");
        }

        private static void CardShown()
        {
            // The issue's first example: an idle 8 GB discrete card and 1 GB in use on the integrated one, no models.
            var idle = HybridLaptop(discreteModel: 0);
            var shown = GpuMemory.Choose(idle, new uint[0]);
            Assert(shown.Name == "Discrete" && shown.Used == Gb / 8, "Without models the largest card was not shown with its own usage.");

            // The issue's second example: a model with 4 GB on one card, 5 GB of other programs on the other.
            var cards = HybridLaptop(integratedApps: 5 * Gb);
            var model = new LocalModel { Name = "m", Where = "Windows", Vram = 4 * Gb, GpuHolders = new List<uint> { 10 } };
            shown = GpuMemory.Choose(cards, model.GpuHolders);
            Assert(shown.Name == "Discrete", "The card with the model was not the one shown.");
            Assert(GpuMemory.Choose(cards, new uint[] { 20 }).Name == "Integrated", "A model on the smaller card did not make it the one shown.");
            Assert(LocalProvider.ModelsOnCard(new[] { model }, shown, 2) == 4 * Gb, "The model's part is not its memory on the card shown.");
            Assert(LocalProvider.ModelsOnCard(new[] { model }, cards.Single(c => c.Name == "Integrated"), 2) == 0, "A model was charged to a card it is not on.");

            // Models sharing their processes (WSL's virtual machine) never take more than those processes use there.
            var a = new LocalModel { Name = "a", Where = "WSL", Vram = 3 * Gb, GpuHolders = new List<uint> { 10 } };
            var b = new LocalModel { Name = "b", Where = "WSL", Vram = 3 * Gb, GpuHolders = a.GpuHolders };
            Assert(LocalProvider.ModelsOnCard(new[] { a, b }, shown, 2) == 4 * Gb, "Models sharing a process took more than it uses on the card.");

            // A model whose processes are unknown is placed only on a PC with one card, or when cards cannot be told apart.
            var unknown = new LocalModel { Name = "u", Where = "Windows", Vram = 2 * Gb };
            Assert(LocalProvider.ModelsOnCard(new[] { unknown }, shown, 2) == 0, "A model of unknown place was charged to one of two cards.");
            Assert(LocalProvider.ModelsOnCard(new[] { unknown }, shown, 1) == 2 * Gb, "A model on the only card was left out.");
            Assert(LocalProvider.ModelsOnCard(new[] { unknown, model }, new GpuCard { Total = 8 * Gb }, 0) == 6 * Gb, "Without cards told apart the models' figures were not kept.");
        }

        private static void SharedPort()
        {
            // Two Ollama models on one port and a llama-server alone on another; a third port's process is unknown.
            var models = new List<LocalModel>
            {
                new LocalModel { Name = "a", Port = 11434, Vram = 3 * Gb },
                new LocalModel { Name = "b", Port = 11434, Vram = 2 * Gb },
                new LocalModel { Name = "c", Port = 8080, Vram = Gb },
                new LocalModel { Name = "d", Port = 9000, Vram = Gb },
            };
            int asked = 0;
            LocalProvider.ShareHolders(models, port =>
            {
                asked++;
                return port == 11434 ? new List<uint> { 20 } : port == 8080 ? new List<uint> { 30 } : null;
            });
            Assert(asked == 3, "The processes were looked up " + asked + " times for three ports.");
            Assert(models[0].GpuHolders != null && ReferenceEquals(models[0].GpuHolders, models[1].GpuHolders), "Models on one port do not share its processes.");
            Assert(models[2].GpuHolders.SequenceEqual(new uint[] { 30 }) && models[3].GpuHolders == null, "A port's processes went to the wrong model, or unknown ones were invented.");

            // On the issue's laptop, the server on the smaller card makes it the one shown, with both its models.
            var cards = HybridLaptop(integratedApps: 4 * Gb);
            var shown = GpuMemory.Choose(cards, models.Take(2).SelectMany(m => m.GpuHolders));
            Assert(shown.Name == "Integrated" && LocalProvider.ModelsOnCard(models.Take(2), shown, 2) == 4 * Gb, "Two models on one server lost their card.");
        }

        private static void CardsWithoutCounters()
        {
            var adapters = new[]
            {
                new GpuMemory.DxgiCard { Luid = Integrated, Name = "Integrated", Total = 2 * Gb },
                new GpuMemory.DxgiCard { Luid = Discrete, Name = "Discrete", Total = 8 * Gb },
            };
            // Only the integrated card has counter instances: the discrete one is still a card, and the largest.
            var partly = GpuMemory.Cards(adapters, new List<GpuMemory.Sample> { Sample("pid_20_luid_0x00000000_0x00016AC1_phys_0", Gb) },
                new List<GpuMemory.Sample> { Sample("luid_0x00000000_0x00016AC1_phys_0", Gb) });
            Assert(partly.Count == 2 && GpuMemory.Choose(partly, new uint[0]).Name == "Discrete", "A card without counter instances was dropped.");

            // No counters at all: every card stays, with its memory.
            var none = GpuMemory.Cards(adapters, new List<GpuMemory.Sample>(), new List<GpuMemory.Sample>());
            Assert(none.Count == 2 && none.All(c => c.Used == 0) && GpuMemory.Choose(none, new uint[] { 10 }).Total == 8 * Gb, "Without counters the cards were lost.");

            // Without figures per process on the card, a server's own figure counts on a single card only.
            var model = new LocalModel { Name = "m", Vram = 4 * Gb, GpuHolders = new List<uint> { 10 } };
            var single = GpuMemory.Cards(adapters.Skip(1), new List<GpuMemory.Sample>(), new List<GpuMemory.Sample> { Sample("luid_0x00000000_0x00019EB7_phys_0", 5 * Gb) }).Single();
            Assert(single.Used == 5 * Gb && LocalProvider.ModelsOnCard(new[] { model }, single, 1) == 4 * Gb, "Missing process figures erased the server's figure on the only card.");
            Assert(LocalProvider.ModelsOnCard(new[] { model }, none.Single(c => c.Name == "Discrete"), 2) == 0, "Missing process figures placed a model on one of two cards.");
        }

        private static void LiveCards()
        {
            // The PC running the tests may have no hardware card (a virtual machine): then the list is empty.
            foreach (var card in GpuMemory.DxgiCards())
            {
                Assert(Regex.IsMatch(card.Luid, "^LUID_0X[0-9A-F]{8}_0X[0-9A-F]{8}$"), "A LUID is not in the counters' form: " + card.Luid);
                Assert(card.Total > 0 && !string.IsNullOrEmpty(card.Name), "A card has no memory or name.");
            }
            var shown = GpuMemory.CardFor(new uint[0]);
            Assert(shown == null || shown.Used <= shown.Total || shown.Total == 0, "The card shown uses more than it has.");
        }
    }
}
