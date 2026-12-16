using System.Text.RegularExpressions;

namespace BrimDeck.Core;

public static class RemoteGpuPresentation
{
    public static string ShortModel(string model)
    {
        string name = Regex.Replace(model.Trim(), @"^(NVIDIA\s+)?(GeForce\s+|Quadro\s+|Tesla\s+)?", "", RegexOptions.IgnoreCase);
        name = Regex.Replace(name, @"^RTX\s+(?=A?\d)", "", RegexOptions.IgnoreCase);
        return Regex.Replace(name, @"\s+Generation$", "", RegexOptions.IgnoreCase);
    }

    public static IReadOnlyList<RemoteGpuGroup> Groups(RemoteGpuInventory? inventory) => inventory?.Available != true ? [] :
        inventory.Devices.Where(d => d.Count > 0 && !string.IsNullOrWhiteSpace(d.Model))
            .GroupBy(d => ShortModel(d.Model), StringComparer.OrdinalIgnoreCase)
            .Select(g => new RemoteGpuGroup(g.Key, g.Sum(d => d.Count))).OrderBy(g => g.Model, StringComparer.OrdinalIgnoreCase).ToArray();

    public static string InlineSummary(RemoteGpuInventory? inventory) =>
        string.Join(" · ", Groups(inventory).Select(g => $"{g.Model} ×{g.Count}"));
}
