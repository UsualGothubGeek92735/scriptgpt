namespace ScriptGPT;

public sealed record ThinkingPreset(string Name, int ReviewBonus, string Guidance);

/// <summary>
/// How hard the agent thinks before answering. Levels adjust the number of
/// self-review rounds and add guidance to the system prompt.
/// </summary>
public static class ThinkingLevels
{
    public static readonly IReadOnlyDictionary<string, ThinkingPreset> Presets =
        new Dictionary<string, ThinkingPreset>(StringComparer.OrdinalIgnoreCase)
        {
            ["quick"] = new(
                "quick",
                -2,
                "Be concise. Skip optional verification and prefer a direct answer."),
            ["normal"] = new(
                "normal",
                0,
                "Think before acting. Verify important claims with tools."),
            ["high"] = new(
                "high",
                2,
                "Plan carefully, consider edge cases and verify every claim before answering."),
            ["max"] = new(
                "max",
                4,
                "Be exhaustive: weigh alternatives, test edge cases and verify everything."),
        };

    public static IReadOnlyList<string> Names => new[] { "quick", "normal", "high", "max" };

    public static ThinkingPreset Resolve(string? name) =>
        name is not null && Presets.TryGetValue(name, out var preset)
            ? preset
            : Presets["normal"];

    public static int AdjustRounds(int baseRounds, string? level) =>
        Math.Clamp(baseRounds + Resolve(level).ReviewBonus, 0, 20);

    public static string Guidance(string? level) => Resolve(level).Guidance;
}
