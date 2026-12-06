using System.Globalization;
using System.Text.RegularExpressions;
using Atlas.Api;
using Atlas.XUnit;
using Vintagestory.API.MathTools;
using Xunit;

namespace Pulse.Scenarios;

/// <summary>The Stratum timings against a real Stratum server, which is the only place the contract
/// can be proven: that the type Pulse binds by name is the one the server loaded, that a lease taken
/// from outside the admin's switch records, and that the admin's own <c>/stratum timings</c> keeps
/// working while Pulse reads. The fake in the unit suite can only check the arithmetic.
/// <para>Runs in the Stratum lane only (<c>stratum.yml</c>, <c>--filter "Category=Stratum"</c>), on an
/// install that <c>StratumServer --stratum-prepare-only</c> made. Anywhere else the class returns at
/// once, unless <c>PULSE_STRATUM_SCENARIOS=1</c> is set, and then its first assertion is that the
/// server really is Stratum. The fixture seeds a <c>stratum.json</c> at the root of the data path with
/// the statistics reporter off, so that test boots never show up in Stratum's public server count, and
/// lists the whole admin report rather than its top thirty. Bursts are twenty ticks a second apart, so
/// one lands inside a scenario.</para></summary>
[Trait("Category", "Stratum")]
[AtlasDataFiles("data/stratum")]
public class StratumScenarios : AtlasScenarioBase
{
    private const int Port = 29487;
    private const int BurstTicks = 20;
    private const int Creatures = 40;

    /// <summary>The longest wait for something that happens once per cycle: the second of idle time, a
    /// warm-up tick and the burst, with room for a slow runner.</summary>
    private const int CycleTicks = 400;

    private const string ChickenSeconds = "pulse_stratum_entity_tick_seconds_total{type=\"chicken\"}";

    private static readonly string[] Families =
    [
        "pulse_stratum_behavior_tick_seconds_total{",
        "pulse_stratum_ai_task_tick_seconds_total{",
        "pulse_stratum_entity_tick_seconds_total{",
        "pulse_stratum_entity_ticks_total{",
        "pulse_stratum_timed_ticks_total ",
    ];

    private static int players;

    /// <summary>Whether this run is the lane's. False anywhere else, where there is nothing to prove.</summary>
    private static bool Skip()
    {
        if (StratumLane.OptedIn)
        {
            return false;
        }

        Console.WriteLine($"Skipped: set {StratumLane.OptInVariable}=1 on a Stratum install to run the Stratum lane.");
        return true;
    }

    /// <summary>A player, so that the creatures around them are ticked, and a few dozen chickens, which
    /// have behaviors and AI tasks of their own.</summary>
    private async Task SpawnCreatures()
    {
        ITestPlayer anchor = await World.JoinPlayer($"stratum-anchor-{Interlocked.Increment(ref players)}");
        for (int i = 0; i < Creatures; i++)
        {
            World.SpawnEntity("game:chicken-hen", anchor.Position.Offset((i % 8) * 2 - 8, 1, (i / 8) * 2 - 4));
        }

        await World.Ticks(20);
        Assert.True(
            World.Api.World.LoadedEntities.Count >= Creatures,
            $"only {World.Api.World.LoadedEntities.Count} entities are loaded, fewer than the {Creatures} spawned");
    }

    private static double Timed(string body) => Scrape.Value(body, "pulse_stratum_timed_ticks_total");

    /// <summary>The sum of every series of one family, whatever its labels.</summary>
    private static double Sum(string body, string family)
        => body.Split('\n')
            .Where(line => line.StartsWith(family + "{", StringComparison.Ordinal))
            .Sum(line => double.Parse(line[(line.LastIndexOf(' ') + 1)..], CultureInfo.InvariantCulture));

    /// <summary>Ticks one at a time until a burst has completed since <paramref name="timed"/> was read,
    /// and returns the body that shows it. One tick at a time so that no scrape can see two bursts.</summary>
    private async Task<string> NextBurst(double timed)
    {
        string body = string.Empty;
        for (int tick = 0; tick < CycleTicks; tick++)
        {
            await World.Ticks(1);
            body = await Scrape.Metrics(Port);
            if (Timed(body) != timed)
            {
                return body;
            }
        }

        Assert.Fail($"no burst completed in {CycleTicks} ticks:\n{body}");
        return body;
    }

    /// <summary>The count a first scrape starts from: the burst in progress is behind it.</summary>
    private async Task<(string Body, double Timed)> AfterABurst()
    {
        string body = await Scrape.Metrics(Port);
        body = await NextBurst(Timed(body));
        return (body, Timed(body));
    }

    private async Task StopAdminTimings()
    {
        await World.ExecuteCommand("/stratum timings stop");
        await World.ExecuteCommand("/stratum timings reset");
        await World.Ticks(2);
    }

    /// <summary>What Pulse said above a notification: nothing, on a server where every read worked.</summary>
    private async Task AssertNoPulseWarnings()
    {
        string log = await ServerLog.WaitFor(World);
        string[] pulse = log.Split('\n')
            .Where(line => line.Contains("[pulse]", StringComparison.Ordinal)
                && (line.Contains("[Warning]", StringComparison.Ordinal) || line.Contains("[Error]", StringComparison.Ordinal)))
            .ToArray();
        Assert.True(pulse.Length == 0, "Pulse warned:\n" + string.Join('\n', pulse));
    }

    [AtlasScenario(TimeoutMs = 180_000)]
    public async Task Pulse_BindsStratumsContract_AndSaysSo()
    {
        if (Skip())
        {
            return;
        }

        StratumLane.RequireStratum();
        await World.Ticks(5);

        const string Started = "[pulse] Pulse reads Stratum's entity timings: bursts of 20 ticks every 1s.";
        string log = await ServerLog.WaitFor(World, Started);
        Assert.Contains(Started, log);
        Assert.DoesNotContain("Pulse cannot", log);

        await AssertNoPulseWarnings();
    }

    [AtlasScenario(TimeoutMs = 180_000)]
    public async Task Families_Appear_AfterOneBurst()
    {
        if (Skip())
        {
            return;
        }

        StratumLane.RequireStratum();
        await SpawnCreatures();

        (string body, _) = await AfterABurst();

        string served = string.Join('\n', body.Split('\n').Where(line => line.StartsWith("pulse_stratum_", StringComparison.Ordinal)));
        foreach (string family in Families)
        {
            Assert.True(served.Contains(family, StringComparison.Ordinal), $"{family} is not served; the Stratum families are:\n{served}");
        }

        // The chickens are in it as what they are: a type, and the behaviors and tasks they run.
        Assert.Contains("pulse_stratum_entity_ticks_total{type=\"chicken\"} ", served);
        Assert.Matches("pulse_stratum_behavior_tick_seconds_total\\{[^}]*modid=\"[^\"]+\"[^}]*\\} ", served);
        Assert.Matches("pulse_stratum_ai_task_tick_seconds_total\\{[^}]*task=\"[^\"]+\"[^}]*\\} ", served);
        Assert.True(Sum(body, "pulse_stratum_entity_tick_seconds_total") > 0, body);

        await AssertNoPulseWarnings();
    }

    [AtlasScenario(TimeoutMs = 240_000)]
    public async Task TimedTicks_AreBurstTicks_ForEveryBurstThatCompleted()
    {
        if (Skip())
        {
            return;
        }

        StratumLane.RequireStratum();
        await SpawnCreatures();

        (_, double first) = await AfterABurst();
        Assert.Equal(0, first % BurstTicks);

        // Each burst adds exactly BurstTicks, and nothing adds anything between two of them: the
        // count is of whole ticks between two snapshots, not of ticks that went by.
        double previous = first;
        for (int burst = 1; burst <= 3; burst++)
        {
            double now = Timed(await NextBurst(previous));
            Assert.Equal(previous + BurstTicks, now);
            previous = now;
        }

        await AssertNoPulseWarnings();
    }

    [AtlasScenario(TimeoutMs = 240_000)]
    public async Task AdminReport_ListsEveryEntityPulseTimed_AfterAPulseBurst()
    {
        if (Skip())
        {
            return;
        }

        StratumLane.RequireStratum();
        await SpawnCreatures();
        await StopAdminTimings();

        // Starts right after a burst, so that the next one is inside the admin's window from its
        // first tick to its last.
        (string before, double timed) = await AfterABurst();
        double servedBefore = Scrape.Value(before, ChickenSeconds);

        CommandResult start = await World.ExecuteCommand("/stratum timings start");
        Assert.True(start.Ok, start.Message);
        await World.Ticks(2);

        string after = await NextBurst(timed);
        await World.Ticks(3);
        double servedMs = (Scrape.Value(after, ChickenSeconds) - servedBefore) * 1000;
        Assert.True(servedMs > 0, "Pulse timed no chicken tick in the burst");

        CommandResult stop = await World.ExecuteCommand("/stratum timings stop");
        Assert.True(stop.Ok, stop.Message);
        CommandResult report = await World.ExecuteCommand("/stratum timings report");
        Assert.True(report.Ok, report.Message);

        // The report is the admin's, drained as it always was. Its calls are drain windows, not entity
        // ticks, so what is compared is time: a reader that took anything from the accumulator would
        // show as less chicken time in the report than Pulse alone says it saw in one burst.
        double reportedMs = Regex.Matches(report.Message, @"entity\.type\.chicken\S* calls=\d+ total=(\d+(?:[.,]\d+)?)ms")
            .Sum(row => double.Parse(row.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture));
        Assert.True(reportedMs > 0, "the admin's report lists no chicken: " + report.Message);
        Assert.True(
            reportedMs >= servedMs * 0.99,
            $"the admin's report holds {reportedMs} ms of chicken ticks, less than the {servedMs} ms Pulse timed in one burst of the same window");

        await StopAdminTimings();
        await AssertNoPulseWarnings();
    }

    [AtlasScenario(TimeoutMs = 240_000)]
    public async Task AdminStop_DuringABurst_DoesNotStopPulsesLease()
    {
        if (Skip())
        {
            return;
        }

        StratumLane.RequireStratum();
        await SpawnCreatures();
        await StopAdminTimings();

        // From the end of one burst to the start of the next: with the admin's switch off, recording
        // means Pulse's lease, so a burst is under way from the first tick that Stratum records.
        (string body, double timed) = await AfterABurst();
        Assert.False(StratumLane.Recording, "Stratum records between two bursts with the admin's switch off");
        double servedBefore = Sum(body, "pulse_stratum_entity_ticks_total");
        for (int tick = 0; !StratumLane.Recording; tick++)
        {
            Assert.True(tick < CycleTicks, "no burst ever started");
            await World.Ticks(1);
        }

        // The admin comes and goes in the middle of it.
        CommandResult start = await World.ExecuteCommand("/stratum timings start");
        Assert.True(start.Ok, start.Message);
        await World.Ticks(1);
        CommandResult stop = await World.ExecuteCommand("/stratum timings stop");
        Assert.True(stop.Ok, stop.Message);
        await World.Ticks(2);

        Assert.True(StratumLane.Recording, "the admin's stop ended Pulse's recording");

        body = await NextBurst(timed);
        Assert.Equal(timed + BurstTicks, Timed(body));
        Assert.True(
            Sum(body, "pulse_stratum_entity_ticks_total") > servedBefore,
            "the burst that the admin stopped in the middle of recorded no entity tick");

        // The lease went back with the burst, and the admin's switch is off: nothing records.
        Assert.False(StratumLane.Recording, "Stratum still records after the burst");

        await StopAdminTimings();
        await AssertNoPulseWarnings();
    }

    [AtlasScenario(TimeoutMs = 180_000)]
    public async Task Reload_SaysTheStratumTimingsAreOn()
    {
        if (Skip())
        {
            return;
        }

        StratumLane.RequireStratum();
        await World.Ticks(5);

        CommandResult reloaded = await World.ExecuteCommand("/pulse reload");

        Assert.True(reloaded.Ok, reloaded.Message);
        Assert.Equal(
            "Reloaded pulse.json. Attribution is off. Stratum entity timings are on: bursts of 20 ticks every 1s. "
                + "Nothing else in the file differs from what the server is running.",
            reloaded.Message);

        await AssertNoPulseWarnings();
    }
}
