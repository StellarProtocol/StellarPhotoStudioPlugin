using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio.Posing;

/// <summary>
/// The Expression combo's rows (approved prototype "photostudio-expression-picker"): "None" first, then every expression
/// in game order, so row i = expression i − 1 and <see cref="PosingController.ExpressionIndex"/> + 1 is the selected row.
/// The framework reads the rows only when the list opens, but they are still cached: rebuilt only when the expression
/// list (instance or count) or the "None" text (a language switch swaps the catalog string instance) changes.
/// </summary>
internal sealed class ExpressionRows
{
    private readonly List<ComboRow> _rows = new();
    private IReadOnlyList<ExpressionInfo>? _builtFrom;
    private int _builtCount = -1;
    private string? _builtNone;

    public IReadOnlyList<ComboRow> Get(IReadOnlyList<ExpressionInfo> expressions, string none)
    {
        if (ReferenceEquals(expressions, _builtFrom) && expressions.Count == _builtCount && ReferenceEquals(none, _builtNone))
            return _rows;
        _builtFrom = expressions;
        _builtCount = expressions.Count;
        _builtNone = none;
        _rows.Clear();
        _rows.Add(new ComboRow(none) { SearchKey = none });
        foreach (var e in expressions)
            // Rich-text labels: escape the game's name; search against the plain one.
            _rows.Add(new ComboRow(Plugin.EscapePickerName(e.Name)) { SearchKey = e.Name });
        return _rows;
    }
}
