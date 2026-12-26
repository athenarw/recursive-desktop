namespace RecursiveDesktop.Core;

/// <summary>A one-click arrangement: slots in percent of a monitor's usable area, in reading order.</summary>
public sealed record ArrangePreset(string Id, string Name, string Description, IReadOnlyList<(double X, double Y, double W, double H)> Slots);

/// <summary>Built-in arrangements: the Windows 11 Snap layouts, plus equal columns with one column split into stacked windows.</summary>
public static class ArrangePresets
{
    private const double T = 100.0 / 3; // one third, exactly

    public static readonly IReadOnlyList<ArrangePreset> All = new[]
    {
        new ArrangePreset("thirds", "Thirds", "Three equal columns, full height",
            new[] { (0.0, 0.0, T, 100.0), (T, 0.0, T, 100.0), (2 * T, 0.0, T, 100.0) }),
        StackedColumn(3, 2, 3), StackedColumn(3, 1, 3), StackedColumn(3, 0, 3),
        StackedColumn(3, 2, 4), StackedColumn(3, 1, 4), StackedColumn(3, 0, 4),
        new ArrangePreset("halves", "Halves", "Two equal columns, full height (Snap)",
            new[] { (0.0, 0.0, 50.0, 100.0), (50.0, 0.0, 50.0, 100.0) }),
        StackedColumn(2, 1, 2), StackedColumn(2, 0, 2),
        StackedColumn(2, 1, 3), StackedColumn(2, 0, 3),
        StackedColumn(2, 1, 4), StackedColumn(2, 0, 4),
        new ArrangePreset("two-thirds-left", "⅔ + ⅓", "Wide left, narrow right (Snap)",
            new[] { (0.0, 0.0, 2 * T, 100.0), (2 * T, 0.0, T, 100.0) }),
        new ArrangePreset("two-thirds-right", "⅓ + ⅔", "Narrow left, wide right (Snap)",
            new[] { (0.0, 0.0, T, 100.0), (T, 0.0, 2 * T, 100.0) }),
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
    /// Two or three equal columns where one column (0 = leftmost) is split into
    /// <paramref name="rows"/> (2 to 4) equal stacked windows. Slots are in reading order: column by column, top to bottom.
    /// </summary>
    private static ArrangePreset StackedColumn(int columns, int column, int rows)
    {
        double width = 100.0 / columns;
        var slots = new List<(double X, double Y, double W, double H)>();
        for (int c = 0; c < columns; c++)
        {
            if (c == column)
                for (int r = 0; r < rows; r++) slots.Add((c * width, r * 100.0 / rows, width, 100.0 / rows));
            else
                slots.Add((c * width, 0.0, width, 100.0));
        }
        var where = column == 0 ? "left" : column == columns - 1 ? "right" : "middle";
        var frac = rows switch { 2 => "½", 3 => "⅓", _ => "¼" };
        var (name, count) = columns == 2 ? ("Halves", "Two") : ("Thirds", "Three");
        return new ArrangePreset($"{name.ToLowerInvariant()}-{rows}-{where}", $"{name}, {rows} stacked {where}",
            $"{count} equal columns; the {where} one split into {rows} stacked windows, each {frac} high ({slots.Count} windows)",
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
