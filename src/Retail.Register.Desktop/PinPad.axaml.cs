using Avalonia.Controls;
using Avalonia.Interactivity;
using System.Text;

namespace Retail.Register.Desktop;

public sealed partial class PinPad : UserControl
{
    private readonly StringBuilder _input = new();
    private bool _isMasked = true;
    private string? _decimalSeparator;
    private bool _hasSeparator;

    public PinPad()
    {
        InitializeComponent();
        UpdateReadout();
    }

    public string Value => _input.ToString();
    public bool HasValue => _input.Length != 0;

    public bool IsMasked
    {
        get => _isMasked;
        set
        {
            _isMasked = value;
            UpdateReadout();
        }
    }

    public string? DecimalSeparator
    {
        get => _decimalSeparator;
        set
        {
            if (value is not (null or "." or ","))
            {
                throw new ArgumentException("Expected a decimal point or comma.", nameof(value));
            }
            if (_decimalSeparator != value && _hasSeparator)
            {
                Clear();
            }
            _decimalSeparator = value;
            Separator.Content = value;
            Separator.IsVisible = value is not null;
            UpdateReadout();
        }
    }

    internal bool AllowHex
    {
        get => HexKeys.IsVisible;
        set
        {
            if (HexKeys.IsVisible == value) return;
            HexKeys.IsVisible = value;
            Clear();
        }
    }

    private bool IsValidCharacter(char value) => char.IsAsciiDigit(value) || AllowHex && char.IsAsciiHexDigit(value);

    public event EventHandler? ValueChanged;

    public void SetValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        ClearBuffer();
        foreach (var character in value)
        {
            if (IsValidCharacter(character))
            {
                _input.Append(AllowHex ? char.ToUpperInvariant(character) : character);
            }
            else if (AllowHex && character == '-')
            {
                continue; // An entered UUID is normalized back to its standard form on submission.
            }
            else if (_decimalSeparator is not null && !_hasSeparator && character is '.' or ',')
            {
                if (_input.Length == 0) _input.Append('0');
                _hasSeparator = true;
                _input.Append(_decimalSeparator);
            }
            else
            {
                ClearBuffer();
                NotifyChanged();
                return;
            }
        }
        NotifyChanged();
    }

    public void Clear()
    {
        ClearBuffer();
        NotifyChanged();
    }

    private void ClearBuffer()
    {
        for (var index = 0; index < _input.Length; index++) _input[index] = '\0';
        _input.Clear();
        _hasSeparator = false;
    }

    private void OnDigit(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { Content: string { Length: 1 } digit } && IsValidCharacter(digit[0]))
        {
            _input.Append(digit[0]);
            NotifyChanged();
        }
    }

    private void OnSeparator(object? sender, RoutedEventArgs args)
    {
        if (_decimalSeparator is null || _hasSeparator) return;
        if (_input.Length == 0) _input.Append('0');
        _input.Append(_decimalSeparator);
        _hasSeparator = true;
        NotifyChanged();
    }

    private void OnClear(object? sender, RoutedEventArgs args) => Clear();

    private void OnBackspace(object? sender, RoutedEventArgs args)
    {
        if (_input.Length == 0) return;
        var last = _input.Length - 1;
        if (_input[last] is '.' or ',') _hasSeparator = false;
        _input[last] = '\0';
        _input.Length = last;
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        UpdateReadout();
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateReadout()
    {
        Readout.Text = _input.Length == 0 ? (IsMasked ? "Введите PIN" : AllowHex ? "Введите номер чека" : "Введите число")
            : IsMasked ? new string('●', Math.Min(16, _input.Length)) + (_input.Length > 16 ? "…" : "") : _input.ToString();
        Separator.IsEnabled = !_hasSeparator;
    }
}
