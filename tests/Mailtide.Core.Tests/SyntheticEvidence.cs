using System.Text.Json;

namespace Mailtide.Core.Tests;

// Optional machine-readable reports for isolated probes. Callers pass only
// synthetic evidence (never credentials or provider responses).
internal static class SyntheticEvidence
{
    public static void Write<T>(string category, T value)
    {
        if (Environment.GetEnvironmentVariable("MAILTIDE_DAILY_EVIDENCE") is not { Length: > 0 } root) return;
        if (category.Length == 0 || !category.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new ArgumentException("Invalid evidence category.", nameof(category));
        var folder = Directory.CreateDirectory(Path.Combine(root, category));
        using var file = new FileStream(Path.Combine(folder.FullName, $"{Guid.NewGuid():N}.json"), FileMode.CreateNew);
        JsonSerializer.Serialize(file, value);
    }
}
