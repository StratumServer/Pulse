using System.Text.Json;
using Atlas.Api;
using Vintagestory.API.MathTools;
using Xunit;

namespace Pulse.Scenarios;

/// <summary>What the cost scenarios share: a load of chickens to measure against, the arithmetic over
/// a set of windows, and where the numbers are written.</summary>
internal static class CostSupport
{
    public const double TickBudgetMs = 33.333;

    private static readonly JsonSerializerOptions ReportFormat = new() { WriteIndented = true };

    public static object Summarise(TickMeasurement measurement) => new
    {
        measurement.Passes,
        measurement.BusyTime.MedianMs,
        measurement.BusyTime.P95Ms,
    };

    public static double Median(double[] values)
    {
        double[] sorted = [.. values.Order()];
        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 0 ? (sorted[mid - 1] + sorted[mid]) / 2.0 : sorted[mid];
    }

    /// <summary>Asserts the spawned load is actually loaded and ticking, not just that
    /// <c>SpawnEntity</c> was called: a despawn, an out-of-range placement or a chunk that never
    /// loaded would leave the server measuring an idle world while still claiming a busy one.</summary>
    public static void AssertLoadIsLive(IWorldSession world, int spawned)
    {
        int loaded = world.Api.World.LoadedEntities.Count;
        Assert.True(
            loaded >= spawned,
            $"only {loaded} entities are loaded, fewer than the {spawned} spawned; "
                + "the load is not what this measurement thinks it is measuring against");
    }

    public static async Task WriteReport(string fileName, object result)
    {
        // Atlas sets the working directory to the VS install (VINTAGE_STORY) for the embedded
        // server's own sake, so a relative path here would write into a live game install rather
        // than next to the test output. This assembly's own directory is stable regardless.
        string directory = Path.GetDirectoryName(typeof(CostSupport).Assembly.Location)!;
        string json = JsonSerializer.Serialize(result, ReportFormat);
        await File.WriteAllTextAsync(Path.Combine(directory, fileName), json);
        Console.WriteLine(json);
    }

    public static int SpawnCluster(IWorldSession world, BlockPos origin, int target, int spacingBlocks)
    {
        int side = (int)Math.Ceiling(Math.Sqrt(target));
        int half = side * spacingBlocks / 2;
        int spawned = 0;
        for (int x = 0; x < side && spawned < target; x++)
        {
            for (int z = 0; z < side && spawned < target; z++)
            {
                world.SpawnEntity(
                    "game:chicken-hen", origin.Offset((x * spacingBlocks) - half, 1, (z * spacingBlocks) - half));
                spawned++;
            }
        }

        return spawned;
    }
}
