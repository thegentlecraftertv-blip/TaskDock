using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock;

/// <summary>
/// Download-Stapel: Ordner-Symbol im Dock. Klick fächert die neuesten Downloads nach oben auf (gestaffelt animiert);
/// Klick auf eine Datei öffnet sie, Ziehen legt sie woanders ab (z. B. in Discord oder den Explorer).
/// </summary>
internal sealed class DownloadStack
{
    private const int MaxItems = 10;
    private static readonly string[] Skip = { ".crdownload", ".part", ".tmp", ".partial", ".download" };

    private readonly FrameworkElement _anchor;
    private readonly Popup _popup;
    private readonly Func<bool> _isTop;
    private DateTime _closedAt;

    public DownloadStack(FrameworkElement anchor, Func<bool> isTop)
    {
        _anchor = anchor;
        _isTop = isTop;
        _popup = new Popup
        {
            PlacementTarget = anchor,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.None,
        };
        _popup.Closed += (_, _) => _closedAt = DateTime.Now;
    }

    public static string Folder
    {
        get
        {
            try
            {
                var id = new Guid("374DE290-123F-4565-9164-39C4925E467B"); // FOLDERID_Downloads
                if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var p) == 0 && p != IntPtr.Zero)
                {
                    var path = Marshal.PtrToStringUni(p);
                    Marshal.FreeCoTaskMem(p);
                    if (!string.IsNullOrEmpty(path)) return path;
                }
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }

    public void Toggle()
    {
        if (_popup.IsOpen || (DateTime.Now - _closedAt).TotalMilliseconds < 250)
        {
            _popup.IsOpen = false;
            return;
        }
        Open();
    }

    public void Close() => _popup.IsOpen = false;

    private void Open()
    {
        var folder = Folder;
        List<FileSystemInfo> items;
        try
        {
            var dir = new DirectoryInfo(folder);
            items = dir.EnumerateFileSystemInfos()
                .Where(f => (f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0
                            && !Skip.Any(s => f.Name.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(f => f.LastWriteTimeUtc > f.CreationTimeUtc ? f.LastWriteTimeUtc : f.CreationTimeUtc)
                .Take(MaxItems)
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Error("Downloads", ex);
            items = new();
        }

        bool top = _isTop();
        var list = new StackPanel();
        // Neueste Datei am nächsten am Dock: unten (Dock unten) bzw. oben (Dock oben)
        var ordered = top ? items : Enumerable.Reverse(items).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            int fromDock = top ? i : ordered.Count - 1 - i;
            list.Children.Add(Row(ordered[i], fromDock, top));
        }
        if (items.Count == 0)
            list.Children.Add(new TextBlock { Text = "Noch keine Downloads", Margin = new Thickness(14, 10, 14, 10), Opacity = 0.7 });

        var openFolder = new Button
        {
            Content = "Downloads-Ordner öffnen",
            Style = (Style)Application.Current.FindResource("CardButton"),
            Margin = new Thickness(6, 6, 6, 6),
            Padding = new Thickness(12, 6, 12, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 34,
        };
        openFolder.Click += (_, _) =>
        {
            _popup.IsOpen = false;
            Start(folder);
        };

        var panel = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(openFolder, top ? Dock.Bottom : Dock.Bottom);
        panel.Children.Add(openFolder);
        panel.Children.Add(list);

        var card = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 6, 4, 2),
            Width = 300,
            Margin = new Thickness(12),
            Child = panel,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Direction = 270, Opacity = 0.4 },
        };
        card.SetResourceReference(Border.BackgroundProperty, "MenuBg");
        card.SetResourceReference(Border.BorderBrushProperty, "MenuBorder");
        card.SetResourceReference(TextElement.ForegroundProperty, "TextPrimary");
        card.SetResourceReference(TextElement.FontFamilyProperty, "UiFont");

        _popup.Child = card;
        _popup.Placement = top ? PlacementMode.Bottom : PlacementMode.Top;
        _popup.HorizontalOffset = -(300 + 24 - _anchor.ActualWidth) / 2;
        _popup.VerticalOffset = top ? 2 : -2;
        _popup.IsOpen = true;

        // Karte wächst aus dem Symbol heraus
        var scale = new ScaleTransform(0.85, 0.85);
        card.RenderTransformOrigin = new Point(0.5, top ? 0 : 1);
        card.RenderTransform = scale;
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.3 };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
    }

    /// <summary>Eine Datei: Symbol, Name, Alter. Fächert gestaffelt auf (die dem Dock nächste zuerst).</summary>
    private FrameworkElement Row(FileSystemInfo f, int fromDock, bool top)
    {
        var icon = new Image { Width = 30, Height = 30, Source = ShellInterop.GetShellIcon(f.FullName, 64) };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        var name = new TextBlock { Text = f.Name, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
        var info = new TextBlock { Text = Age(f.LastWriteTime) + (f is FileInfo fi ? " · " + Size(fi.Length) : " · Ordner"), FontSize = 11 };
        info.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var text = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Children = { name, info } };
        var content = new DockPanel { Children = { icon, text } };
        DockPanel.SetDock(icon, Dock.Left);

        var row = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(2, 1, 2, 1),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = content,
            ToolTip = f.FullName,
        };
        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "CardHover");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;

        Point? down = null;
        row.MouseLeftButtonDown += (_, e) => down = e.GetPosition(row);
        row.MouseMove += (_, e) =>
        {
            if (down is not Point p || e.LeftButton != MouseButtonState.Pressed) return;
            var now = e.GetPosition(row);
            if (Math.Abs(now.X - p.X) < 6 && Math.Abs(now.Y - p.Y) < 6) return;
            down = null;
            try
            {
                // herausziehen: Datei woanders ablegen (Explorer, Discord, Browser …)
                DragDrop.DoDragDrop(row, new DataObject(DataFormats.FileDrop, new[] { f.FullName }), DragDropEffects.Copy | DragDropEffects.Move);
            }
            catch (Exception ex) { Log.Error("Download ziehen", ex); }
        };
        row.MouseLeftButtonUp += (_, _) =>
        {
            if (down == null) return;
            down = null;
            _popup.IsOpen = false;
            Start(f.FullName);
        };
        row.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            _popup.IsOpen = false;
            // im Explorer zeigen
            try { Process.Start("explorer.exe", $"/select,\"{f.FullName}\""); } catch (Exception ex) { Log.Error("Explorer", ex); }
        };

        // Auffächern: von der Dock-Seite her, jede Zeile etwas später
        var move = new TranslateTransform(0, top ? -14 : 14);
        row.RenderTransform = move;
        row.Opacity = 0;
        var begin = TimeSpan.FromMilliseconds(40 + fromDock * 28);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(260)) { BeginTime = begin, EasingFunction = ease });
        row.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)) { BeginTime = begin });
        return row;
    }

    private static string Age(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalMinutes < 1) return "gerade eben";
        if (d.TotalHours < 1) return $"vor {(int)d.TotalMinutes} min";
        if (d.TotalDays < 1) return $"vor {(int)d.TotalHours} h";
        if (d.TotalDays < 2) return "gestern";
        return t.ToString("d. MMM");
    }

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} B",
    };

    private static void Start(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Öffnen " + target, ex); }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
}
