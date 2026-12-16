using System.Globalization;

namespace Retail.Register.Desktop;

internal readonly record struct TouchEdit(string Text, int Start, int End)
{
    internal int First => Math.Clamp(Math.Min(Start, End), 0, Text.Length);
    internal int Last => Math.Clamp(Math.Max(Start, End), 0, Text.Length);

    internal static TouchEdit Read(Avalonia.Controls.TextBox box) => new(box.Text ?? "", box.SelectionStart, box.SelectionEnd);

    internal TouchEdit Insert(string value, int maxLength) => Replace(First, Last, value, maxLength);

    internal TouchEdit Delete() =>
        Replace(First == Last ? Previous(First) : First, Last, "", 0);

    internal TouchEdit Move(bool forward)
    {
        var index = First != Last ? (forward ? Last : First) : forward ? Next(Last) : Previous(First);
        return new(Text, index, index);
    }

    private TouchEdit Replace(int left, int right, string value, int maxLength)
    {
        if (maxLength > 0 && Text.Length - (right - left) + value.Length > maxLength) return this;
        return new(string.Concat(Text.AsSpan(0, left), value, Text.AsSpan(right)), left + value.Length, left + value.Length);
    }

    private int Previous(int index) => StringInfo.ParseCombiningCharacters(Text).LastOrDefault(boundary => boundary < index);
    private int Next(int index) => StringInfo.ParseCombiningCharacters(Text).FirstOrDefault(boundary => boundary > index, Text.Length);
}
