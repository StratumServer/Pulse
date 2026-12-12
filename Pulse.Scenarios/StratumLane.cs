using System.Reflection;
using Vintagestory.API.Common.Entities;
using Xunit;

namespace Pulse.Scenarios;

/// <summary>What the scenarios of the Stratum lane share: the opt-in variable, and the one question
/// that tells a Stratum server from the game's own. Everything about Stratum is read by name, the way
/// Pulse reads it, because this assembly compiles against the vanilla API.</summary>
internal static class StratumLane
{
    /// <summary>Set to 1 by the Stratum workflow. <c>release.yml</c>, <c>game-watch.yml</c> and a local
    /// <c>atlas run</c> run every scenario of the assembly on a vanilla server, where the Stratum
    /// classes have nothing to prove and return at once.</summary>
    public const string OptInVariable = "PULSE_STRATUM_SCENARIOS";

    private const string ContractTypeName = "Vintagestory.API.Common.Entities.StratumEntityBehaviorTimings";

    public static bool OptedIn => Environment.GetEnvironmentVariable(OptInVariable) == "1";

    /// <summary>Stratum's accumulator in the API the server loaded, or null on any other server.</summary>
    public static Type? Contract => typeof(Entity).Assembly.GetType(ContractTypeName, throwOnError: false);

    /// <summary>The first assertion of every scenario that is about Stratum: a lane that was pointed at
    /// the game's own server would otherwise pass without having tested anything.</summary>
    public static Type RequireStratum()
    {
        Type? contract = Contract;
        Assert.True(
            contract != null,
            $"this server is not Stratum: {ContractTypeName} is not in the API it loaded. The Stratum lane "
                + "needs VINTAGE_STORY to point at a prepared Stratum install (StratumServer --stratum-prepare-only).");
        return contract;
    }

    /// <summary>Whether Stratum is recording right now, for whatever reason: the admin's switch or a
    /// reader's lease.</summary>
    public static bool Recording
        => (bool)RequireStratum().GetProperty("Enabled", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
}
