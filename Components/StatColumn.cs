using Microsoft.AspNetCore.Components;

namespace MyPrivateWatchlist.Components;

/// <summary>A column of <see cref="StatTable{TItem}"/>.</summary>
public sealed class StatColumn<TItem>
{
    public required string Label { get; init; }
    /// <summary>Header tooltip, e.g. how the value is computed.</summary>
    public string? Title { get; init; }
    /// <summary>Plain-text cell content (used when <see cref="Template"/> is null).</summary>
    public Func<TItem, string>? Text { get; init; }
    /// <summary>Custom cell markup.</summary>
    public RenderFragment<TItem>? Template { get; init; }
    /// <summary>Value the column sorts by; null makes the column unsortable. Rows whose key is null sort last.</summary>
    public Func<TItem, IComparable?>? SortKey { get; init; }
    /// <summary>Right-aligned, tabular digits, sorts descending first.</summary>
    public bool Numeric { get; init; } = true;
    /// <summary>When set, cells are shaded by where the value sits between the column's min and max.</summary>
    public Func<TItem, double?>? HeatValue { get; init; }
    public bool HeatLowIsBetter { get; init; }
}
