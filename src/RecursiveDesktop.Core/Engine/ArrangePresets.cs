namespace RecursiveDesktop.Core;

/// <summary>A one-click arrangement: slots in percent of a monitor's usable area, in reading order.</summary>
public sealed record ArrangePreset(string Id, string Name, string Description, IReadOnlyList<(double X, double Y, double W, double H)> Slots);

/// <summary>Built-in arrangements: the Windows 11 Snap layouts, plus equal columns.</summary>
public static class ArrangePresets
{
    private const double T = 100.0 / 3; // one third, exactly

    public static readonly IReadOnlyList<ArrangePreset> All = new[]
    {
        new ArrangePreset("thirds", "Thirds", "Three equal columns, full height",
            new[] { (0.0, 0.0, T, 100.0), (T, 0.0, T, 100.0), (2 * T, 0.0, T, 100.0) }),
        StackedThird(2, 3), StackedThird(1, 3), StackedThird(0, 3),
        StackedThird(2, 4), StackedThird(1, 4), StackedThird(0, 4),
        new ArrangePreset("halves", "Halves", "Two equal columns, full height (Snap)",
            new[] { (0.0, 0.0, 50.0, 100.0), (50.0, 0.0, 50.0, 100.0) }),
        new ArrangePreset("two-thirds-left", "⅔ + ⅓", "Wide left, narrow right (Snap)",
            new[] { (0.0, 0.0, 2 * T, 100.0), (2 * T, 0.0, T, 100.0) }),
        new ArrangePreset("two-thirds-right", "⅓ + ⅔", "Narrow left, wide right (Snap)",
            new[] { (0.0, 0.0, T, 100.0), (T, 0.0, 2 * T, 100.0) }),
        new ArrangePreset("half-stack-right", "Half + 2 stacked", "Left half, two stacked on the right (Snap)",
            new[] { (0.0, 0.0, 50.0, 100.0), (50.0, 0.0, 50.0, 50.0), (50.0, 50.0, 50.0, 50.0) }),
        new ArrangePreset("stack-left-half", "2 stacked + half", "Two stacked on the left, right half",
            new[] { (0.0, 0.0, 50.0, 50.0), (0.0, 50.0, 50.0, 50.0), (50.0, 0.0, 50.0, 100.0) }),
        new ArrangePreset("quarters", "Quarters", "Four equal quarters (Snap)",
            new[] { (0.0, 0.0, 50.0, 50.0), (50.0, 0.0, 50.0, 50.0), (0.0, 50.0, 50.0, 50.0), (50.0, 50.0, 50.0, 50.0) }),
        new ArrangePreset("quarter-half-quarter", "¼ + ½ + ¼", "Narrow, wide, narrow: for wide screens (Snap)",
            new[] { (0.0, 0.0, 25.0, 100.0), (25.0, 0.0, 50.0, 100.0), (75.0, 0.0, 25.0, 100.0) }),
        new ArrangePreset("top-bottom", "Top + bottom", "Two rows: for portrait screens (Snap)",
            new[] { (0.0, 0.0, 100.0, 50.0), (0.0, 50.0, 100.0, 50.0) }),
        new ArrangePreset("full", "Full", "Each window fills the usable area (stacked)",
            new[] { (0.0, 0.0, 100.0, 100.0) }),
    };

    /// <summary>
    /// Three equal columns where one column (0 = left, 1 = middle, 2 = right) is split into
    /// <paramref name="rows"/> equal stacked windows. Slots are in reading order: column by column, top to bottom.
    /// </summary>
    private static ArrangePreset StackedThird(int column, int rows)
    {
        var slots = new List<(double X, double Y, double W, double H)>();
        for (int c = 0; c < 3; c++)
        {
            if (c == column)
                for (int r = 0; r < rows; r++) slots.Add((c * T, r * 100.0 / rows, T, 100.0 / rows));
            else
                slots.Add((c * T, 0.0, T, 100.0));
        }
        var where = column switch { 0 => "left", 1 => "middle", _ => "right" };
        var frac = rows == 3 ? "⅓" : "¼";
        return new ArrangePreset($"thirds-{rows}-{where}", $"Thirds, {rows} stacked {where}",
            $"Three equal columns; the {where} one split into {rows} stacked windows, each {frac} high ({slots.Count} windows)",
            slots);
    }

    /// <summary>
    /// Put <paramref name="apps"/> (already in the order you want them filled) into the preset's slots on one
    /// monitor. With "Full" every app gets the whole area; otherwise extra apps beyond the slots are left alone.
    /// Returns the apps that were moved.
    /// </summary>
    public static List<AppEntry> Apply(ArrangePreset preset, IReadOnlyList<AppEntry> apps, MonitorInfo monitor)
    {
        var moved = new List<AppEntry>();
        bool fill = preset.Slots.Count == 1;
        for (int i = 0; i < apps.Count && (fill || i < preset.Slots.Count); i++)
        {
            var (x, y, w, h) = preset.Slots[fill ? 0 : i];
            var a = apps[i];
            a.Place.Monitor = Monitors.SpecFor(monitor, a.Place.Monitor);
            a.Place.Rect.X = Math.Round(x, 4);
            a.Place.Rect.Y = Math.Round(y, 4);
            a.Place.Rect.W = Math.Round(w, 4);
            a.Place.Rect.H = Math.Round(h, 4);
            a.Place.State = TargetState.Normal;
            moved.Add(a);
        }
        return moved;
    }
}
