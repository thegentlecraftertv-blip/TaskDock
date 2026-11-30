using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace TaskDock.Widgets;

/// <summary>
/// Text, dessen Zeichen beim Wechsel einzeln nach oben herausrollen und von unten hereinrollen – wie ein
/// Zählwerk. Für die Uhr im Dock: Es bewegt sich nur die Ziffer, die sich wirklich ändert.
/// </summary>
internal sealed class RollingText : StackPanel
{
    private string _text = "";

    public RollingText()
    {
        Orientation = Orientation.Horizontal;
    }

    public double TextSize { get; set; } = 14.5;
    public FontWeight TextWeight { get; set; } = FontWeights.SemiBold;

    public string Text
    {
        get => _text;
        set => SetText(value, animate: true);
    }

    public void SetText(string text, bool animate)
    {
        if (text == _text) return;
        bool sameShape = text.Length == _text.Length && Children.Count == text.Length;
        if (!sameShape || !animate || !IsLoaded)
        {
            // Länge geändert (z. B. 9:59 → 10:00): neu aufbauen, ohne Bewegung
            Children.Clear();
            foreach (var ch in text) Children.Add(new Grid { ClipToBounds = true, Children = { Glyph(ch) } });
            _text = text;
            return;
        }
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == _text[i]) continue;
            Roll((Grid)Children[i], text[i], delayMs: 0);
        }
        _text = text;
    }

    private TextBlock Glyph(char ch)
    {
        var tb = new TextBlock
        {
            Text = ch.ToString(),
            FontSize = TextSize,
            FontWeight = TextWeight,
            RenderTransform = new TranslateTransform(),
        };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        return tb;
    }

    private void Roll(Grid cell, char ch, int delayMs)
    {
        // alte Ziffer(n) hinausschieben, neue von unten hereinholen
        double h = Math.Max(cell.ActualHeight, TextSize * 1.35);
        var dur = TimeSpan.FromMilliseconds(380);
        var begin = TimeSpan.FromMilliseconds(delayMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

        foreach (var old in cell.Children.OfType<TextBlock>().ToList())
        {
            var t = (TranslateTransform)old.RenderTransform;
            var outAnim = new DoubleAnimation(t.Y, -h, dur) { BeginTime = begin, EasingFunction = ease };
            outAnim.Completed += (_, _) => cell.Children.Remove(old);
            t.BeginAnimation(TranslateTransform.YProperty, outAnim);
            old.BeginAnimation(OpacityProperty, new DoubleAnimation(0, dur) { BeginTime = begin });
        }
        var fresh = Glyph(ch);
        var ft = (TranslateTransform)fresh.RenderTransform;
        ft.Y = h;
        fresh.Opacity = 0;
        cell.Children.Add(fresh);
        ft.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(h, 0, dur) { BeginTime = begin, EasingFunction = ease });
        fresh.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { BeginTime = begin });
    }
}
