using Atlas.Api;
using Atlas.XUnit;
using Xunit;

namespace Pulse.Scenarios;

/// <summary>Measures what the Stratum timings cost a real Stratum server, with the same load and the same
/// arithmetic as <see cref="AttributionCostScenarios"/>: 4000 chickens, dense or spread, and tick busy
/// time read with <c>World.MeasureTicks</c> over windows that alternate between off and on, each on
/// compared against the mean of the two off windows next to it in time.
/// <para>Three kinds of on, because attribution and the Stratum timings run two duty cycles that start
/// together at boot and restart together on every reload, with the same defaults of ten ticks every ten
/// seconds. With both on, each burst measures the other feature's overhead and both costs land on the
/// same ticks, so what an admin who switches both on pays is read here rather than added up:
/// <c>stratum</c> alone, <c>attribution</c> alone, and <c>both</c>. The sum of the first two against the
/// third says what they cost each other.</para>
/// <para>The switch is the config file and <c>/pulse reload</c>, since the Stratum timings have no command of
/// their own. A reload restarts the cycle, so each window waits out the idle second and the warm-up tick
/// of the burst it came in to, as the attribution scenarios do, and the fixture's burst is wide enough
/// (300 ticks) that a whole window fits inside one. Each window checks what it claims to be: the
/// lease is held, or the profiler is on, in the windows that say so and in no other.</para>
/// <para>Slow, read by hand and copied into the README, so a no-op unless
/// <c>PULSE_MEASURE_STRATUM_COST=1</c>, and out of the Stratum lane's filter (<c>Category!=Cost</c>).
/// Run for real on a prepared Stratum install:
/// <c>PULSE_MEASURE_STRATUM_COST=1 dotnet test Pulse.Scenarios --filter "Category=Stratum&amp;Category=Cost"</c>.
/// Each scenario writes its numbers to a JSON file next to the test binaries and prints them.</para></summary>
[Trait("Category", "Stratum")]
[Trait("Category", "Cost")]
[AtlasDataFiles("data/stratumcost")]
public class StratumCostScenarios : AtlasScenarioBase
{
    private const string OptInVariable = "PULSE_MEASURE_STRATUM_COST";
    private const int Port = 29488;
    private const int TargetEntities = 4000;
    private const int MeasuredTicks = 100;
    private const int Rounds = 3;
    private const int SettleOffTicks = 20;
    private const int SettleOnTicks = 60;
    private const int InitialSettleTicks = 60;

    // The fixture's burst, wide open so that a window fits in one.
    private const int FixtureBurstTicks = 300;

    // The shipped defaults of both features (PulseConfig), which cannot be shared across the assembly
    // boundary: Pulse.Scenarios does not reference Pulse's types.
    private const int DefaultBurstTicks = 10;
    private const int DefaultIntervalSeconds = 10;

    private enum Mode
    {
        Off,
        Stratum,
        Attribution,
        Both,
    }

    private static bool OptedIn => Environment.GetEnvironmentVariable(OptInVariable) == "1";

    [AtlasScenario(FreshWorld = true, TimeoutMs = 900_000)]
    public async Task StratumTimings_Cost_Interleaved_DenseCluster()
    {
        if (!OptedIn)
        {
            Skip();
            return;
        }

        await MeasureLoadShape("dense", 1);
    }

    [AtlasScenario(FreshWorld = true, TimeoutMs = 900_000)]
    public async Task StratumTimings_Cost_Interleaved_SpreadAcrossTheLoadedArea()
    {
        if (!OptedIn)
        {
            Skip();
            return;
        }

        await MeasureLoadShape("spread", 2);
    }

    private async Task MeasureLoadShape(string shapeLabel, int spacingBlocks)
    {
        StratumLane.RequireStratum();
        ITestPlayer anchor = await World.JoinPlayer("load-anchor");
        int spawned = CostSupport.SpawnCluster(World, anchor.Position, TargetEntities, spacingBlocks);
        await World.Ticks(InitialSettleTicks);
        CostSupport.AssertLoadIsLive(World, spawned);

        // off, S, off, A, off, B, and again, closed by an off: every on has an off on each side.
        Mode[] ons = [Mode.Stratum, Mode.Attribution, Mode.Both];
        List<Window> windows = [];
        for (int round = 0; round < Rounds; round++)
        {
            foreach (Mode on in ons)
            {
                windows.Add(await Measure(Mode.Off));
                windows.Add(await Measure(on));
            }
        }

        windows.Add(await Measure(Mode.Off));

        double ticksPerSecond = windows[0].Measurement.Passes / windows[0].Measurement.WallTime.TotalSeconds;
        double offMedianMs = CostSupport.Median([.. windows.Where(w => w.Mode == Mode.Off).Select(w => w.Measurement.BusyTime.MedianMs)]);

        // A burst records BurstTicks + 1 ticks of the cycle: the one in which the request is made counts
        // for the engine's own cost though not for the count, for both features.
        double burstTicks = DefaultBurstTicks + 1;
        double dutyFraction = burstTicks / (burstTicks + (DefaultIntervalSeconds * ticksPerSecond));

        Dictionary<Mode, double> delta = [];
        Dictionary<Mode, double> allocated = [];
        foreach (Mode on in ons)
        {
            List<double> ms = [];
            List<double> mb = [];
            for (int i = 1; i < windows.Count - 1; i++)
            {
                if (windows[i].Mode == on)
                {
                    ms.Add(windows[i].Measurement.BusyTime.MedianMs
                        - ((windows[i - 1].Measurement.BusyTime.MedianMs + windows[i + 1].Measurement.BusyTime.MedianMs) / 2.0));
                    mb.Add(windows[i].MegabytesPerTick
                        - ((windows[i - 1].MegabytesPerTick + windows[i + 1].MegabytesPerTick) / 2.0));
                }
            }

            delta[on] = CostSupport.Median([.. ms]);
            allocated[on] = CostSupport.Median([.. mb]);
        }

        object Row(Mode on) => new
        {
            medianPairedDeltaMs = delta[on],
            medianPairedDeltaPctOfBudget = delta[on] / CostSupport.TickBudgetMs * 100,
            medianPairedAllocatedDeltaMbPerTick = allocated[on],
            amortisedMsAtDefault = dutyFraction * delta[on],
            amortisedPctOfBudgetAtDefault = dutyFraction * delta[on] / CostSupport.TickBudgetMs * 100,
            amortisedAllocatedMbPerTickAtDefault = dutyFraction * allocated[on],
        };

        double interaction = delta[Mode.Both] - (delta[Mode.Stratum] + delta[Mode.Attribution]);
        var result = new
        {
            entitiesSpawned = spawned,
            loadShape = shapeLabel,
            spacingBlocks,
            tickBudgetMs = CostSupport.TickBudgetMs,
            offMedianMs,
            ticksPerSecond,
            defaultBurstTicks = DefaultBurstTicks,
            defaultIntervalSeconds = DefaultIntervalSeconds,
            dutyFractionAtDefault = dutyFraction,
            stratum = Row(Mode.Stratum),
            attribution = Row(Mode.Attribution),
            both = Row(Mode.Both),
            bothMinusSumOfTheTwoMs = interaction,
            windows = windows.Select(w => new
            {
                mode = w.Mode.ToString(),
                w.Measurement.Passes,
                w.Measurement.BusyTime.MedianMs,
                w.Measurement.BusyTime.P95Ms,
                allocatedMbPerTick = w.MegabytesPerTick,
            }).ToArray(),
        };

        await CostSupport.WriteReport($"stratum-cost-{shapeLabel}.json", result);

        Assert.True(spawned > 0, "no load was spawned to measure against");
    }

    /// <summary>Sets the mode, waits for it to settle, checks that the server is doing what the mode
    /// says, and reads one window.</summary>
    private async Task<Window> Measure(Mode mode)
    {
        bool stratum = mode is Mode.Stratum or Mode.Both;
        bool attribution = mode is Mode.Attribution or Mode.Both;
        string path = Path.Combine(World.Api.GetOrCreateDataPath("ModConfig"), "pulse.json");
        await File.WriteAllTextAsync(path, Config(stratum, attribution));
        CommandResult reloaded = await World.ExecuteCommand("/pulse reload");
        Assert.True(reloaded.Ok, reloaded.Message);

        await World.Ticks(mode == Mode.Off ? SettleOffTicks : SettleOnTicks);

        Assert.True(StratumLane.Recording == stratum, $"{mode}: Stratum recording is {StratumLane.Recording}, expected {stratum}");
        Assert.True(
            World.Api.World.FrameProfiler.Enabled == attribution,
            $"{mode}: the frame profiler is {World.Api.World.FrameProfiler.Enabled}, expected {attribution}");

        long before = GC.GetTotalAllocatedBytes(false);
        TickMeasurement measurement = await World.MeasureTicks(MeasuredTicks);
        long bytes = GC.GetTotalAllocatedBytes(false) - before;
        Assert.True(
            measurement.Passes + SettleOnTicks + 1 < FixtureBurstTicks,
            "the window does not fit inside one burst of the fixture");

        return new Window(mode, measurement, bytes / 1048576.0 / measurement.Passes);
    }

    private static string Config(bool stratum, bool attribution) =>
        $$"""
        {
          "Enabled": true,
          "Bind": "127.0.0.1",
          "Port": {{Port}},
          "RuntimeMetrics": false,
          "ChunksRefreshSeconds": 30,
          "Attribution": {
            "Enabled": {{(attribution ? "true" : "false")}},
            "BurstTicks": {{FixtureBurstTicks}},
            "IntervalSeconds": 1
          },
          "StratumTimings": {
            "Enabled": {{(stratum ? "true" : "false")}},
            "BurstTicks": {{FixtureBurstTicks}},
            "IntervalSeconds": 1
          }
        }
        """;

    private static void Skip()
        => Console.WriteLine($"Skipped: set {OptInVariable}=1 on a Stratum install to run the real measurement (see class remarks).");

    private sealed record Window(Mode Mode, TickMeasurement Measurement, double MegabytesPerTick);
}
