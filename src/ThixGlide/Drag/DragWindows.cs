using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MatDesktop;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;

namespace ThixGlide.Drag;

/// <summary>
/// The windows of dragging files for the glide engine (<see cref="IDragBridge"/>), all on the UI thread: the <see cref="CatcherWindow"/> under
/// the pointer at an edge (it learns which files a drag holds and, while the mouse is elsewhere, keeps that drag over itself) and the
/// <see cref="CarriedBadge"/> next to the pointer of the computer the files were carried to.
/// </summary>
internal sealed class AvaloniaDragBridge : IDragBridge
{
    /// <summary>How long a finished drag may take to land on the catcher before it hides anyway.</summary>
    private static readonly TimeSpan FinishTimeout = TimeSpan.FromSeconds(2.5);

    private readonly object _badgeGate = new();
    private CatcherWindow? _catcher;
    private CarriedBadge? _badge;
    private TaskCompletionSource<IReadOnlyList<string>?>? _catch;
    private bool _finishing;
    private (string? Text, int X, int Y) _badgeWanted;
    private bool _badgePosted;

    /// <summary>The catcher (tests, snapshots).</summary>
    public CatcherWindow? Catcher => _catcher;

    public Task<IReadOnlyList<string>?> CatchAsync(int x, int y, string text, TimeSpan timeout)
    {
        var caught = new TaskCompletionSource<IReadOnlyList<string>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            _catch?.TrySetResult(null);
            _catch = caught;
            _finishing = false;
            var catcher = EnsureCatcher();
            catcher.Text = text;
            catcher.ShowAt(x, y);
            DispatcherTimer.RunOnce(() =>
            {
                if (_catch == caught && caught.TrySetResult(null))
                {
                    _catch = null;
                    HideCatcher();
                }
            }, timeout);
        });
        return caught.Task;
    }

    public void Hold(int x, int y, string text) => Dispatcher.UIThread.Post(() =>
    {
        _finishing = false;
        var catcher = EnsureCatcher();
        catcher.Text = text;
        catcher.ShowAt(x, y);
    });

    public void Finish() => Dispatcher.UIThread.Post(() =>
    {
        if (_catcher is not { IsVisible: true })
        {
            return;
        }

        // the button goes up over the catcher now: the drop lands there (or the drag simply ends) – then it hides
        _finishing = true;
        DispatcherTimer.RunOnce(() =>
        {
            if (_finishing)
            {
                HideCatcher();
            }
        }, FinishTimeout);
    });

    public void Hide() => Dispatcher.UIThread.Post(HideCatcher);

    public void ShowCarried(string? text, int x, int y)
    {
        // many moves a second: only the last one counts, one update at a time
        lock (_badgeGate)
        {
            _badgeWanted = (text, x, y);
            if (_badgePosted)
            {
                return;
            }

            _badgePosted = true;
        }

        Dispatcher.UIThread.Post(() =>
        {
            (string? Text, int X, int Y) wanted;
            lock (_badgeGate)
            {
                wanted = _badgeWanted;
                _badgePosted = false;
            }

            if (wanted.Text is null)
            {
                _badge?.Hide();
                return;
            }

            _badge ??= new CarriedBadge();
            _badge.Text = wanted.Text;
            _badge.ShowNear(wanted.X, wanted.Y);
        }, DispatcherPriority.Input);
    }

    private CatcherWindow EnsureCatcher()
    {
        if (_catcher is not null)
        {
            return _catcher;
        }

        _catcher = new CatcherWindow();
        _catcher.FilesSeen += (_, files) =>
        {
            if (_catch is { } caught && caught.TrySetResult(files))
            {
                _catch = null;
            }
        };
        _catcher.Dropped += (_, _) =>
        {
            // a drop that was not let go elsewhere (released at the edge itself) only ends the drag
            if (_finishing || _catch is null)
            {
                HideCatcher();
            }
        };
        return _catcher;
    }

    private void HideCatcher()
    {
        _finishing = false;
        _catch?.TrySetResult(null);
        _catch = null;
        _catcher?.Hide();
    }
}

/// <summary>
/// The catcher: a small window of ThixGlide under the pointer. A drag of files over it tells which files (local paths); while the mouse works
/// on another computer it stays under the waiting pointer, so the drag of this computer goes on over it – and lands on it (a copy that does
/// nothing) when the button is let go over there.
/// </summary>
internal sealed class CatcherWindow : MatWindow
{
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold };

    public CatcherWindow()
    {
        Width = 280;
        Height = 68;
        SystemDecorations = SystemDecorations.None;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        CanResize = false;
        Title = "ThixGlide";
        this.Use(BackgroundProperty, "Mat.Surface");
        var icon = new MatIcon { Icon = "upload", Size = 22, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center }
            .Use(MatIcon.ForegroundProperty, "Mat.AccentText");
        DockPanel.SetDock(icon, Dock.Left);
        Content = new Border
        {
            BorderThickness = new Thickness(2),
            Padding = new Thickness(14, 8),
            Child = new DockPanel { Children = { icon, _text } },
        }.Use(Border.BorderBrushProperty, "Mat.Accent");
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    /// <summary>A drag of files came over the catcher: its files (local paths).</summary>
    public event EventHandler<IReadOnlyList<string>>? FilesSeen;

    /// <summary>A drag was let go over the catcher.</summary>
    public event EventHandler? Dropped;

    public string Text
    {
        get => _text.Text ?? "";
        set => _text.Text = value;
    }

    /// <summary>Shows the catcher so that (x, y) of the input layer (Windows: pixels, macOS: points) lies inside it, within its screen.</summary>
    public void ShowAt(int x, int y)
    {
        var scaling = OperatingSystem.IsMacOS() ? Screens.Primary?.Scaling ?? 1 : 1;
        var point = new PixelPoint((int)(x * scaling), (int)(y * scaling));
        var screen = Screens.ScreenFromPoint(point) ?? Screens.Primary;
        var windowScaling = screen?.Scaling ?? 1;
        var width = (int)(Width * windowScaling);
        var height = (int)(Height * windowScaling);
        var bounds = screen?.Bounds ?? new PixelRect(point.X - width, point.Y - height, width * 2, height * 2);
        Position = new PixelPoint(
            Math.Clamp(point.X - width / 2, bounds.X, Math.Max(bounds.X, bounds.Right - width)),
            Math.Clamp(point.Y - height / 2, bounds.Y, Math.Max(bounds.Y, bounds.Bottom - height)));
        if (!IsVisible)
        {
            Show();
        }
    }

    private static IReadOnlyList<string> FilesOf(DragEventArgs e)
    {
        try
        {
            return (e.DataTransfer.TryGetFiles() ?? [])
                .Select(item => item.TryGetLocalPath())
                .OfType<string>()
                .ToList();
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            Log.Warning($"The files of a drag: {exception.Message}");
            return [];
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var files = FilesOf(e);
        e.DragEffects = files.Count > 0 ? e.DragEffects & DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (files.Count > 0)
        {
            FilesSeen?.Invoke(this, files);
        }
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        // never Move: the files stay where they are – the other computer fetched a copy
        e.DragEffects &= DragDropEffects.Copy;
        e.Handled = true;
        Dropped?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>The badge next to the pointer of the computer files were carried to: "Bericht.pdf von MacBook Air – loslassen zum Ablegen".</summary>
internal sealed class CarriedBadge : MatWindow
{
    private readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 460, TextTrimming = TextTrimming.CharacterEllipsis };

    public CarriedBadge()
    {
        SizeToContent = SizeToContent.WidthAndHeight;
        SystemDecorations = SystemDecorations.None;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        CanResize = false;
        Focusable = false;
        IsHitTestVisible = false;
        Title = "ThixGlide";
        this.Use(BackgroundProperty, "Mat.Surface");
        var icon = new MatIcon { Icon = "file", Size = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }
            .Use(MatIcon.ForegroundProperty, "Mat.AccentText");
        Content = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, _text } },
        }.Use(Border.BorderBrushProperty, "Mat.Accent");
    }

    public string Text
    {
        get => _text.Text ?? "";
        set => _text.Text = value;
    }

    /// <summary>Shows the badge below right of (x, y) of the input layer – never under the pointer (the drop target is what lies there).</summary>
    public void ShowNear(int x, int y)
    {
        var scaling = OperatingSystem.IsMacOS() ? Screens.Primary?.Scaling ?? 1 : 1;
        var point = new PixelPoint((int)(x * scaling), (int)(y * scaling));
        var screen = Screens.ScreenFromPoint(point) ?? Screens.Primary;
        var windowScaling = screen?.Scaling ?? 1;
        var width = (int)(Math.Max(Bounds.Width, 120) * windowScaling);
        var height = (int)(Math.Max(Bounds.Height, 30) * windowScaling);
        var offset = (int)(20 * windowScaling);
        var left = point.X + offset;
        var top = point.Y + offset;
        if (screen is { } shown)
        {
            // at the right or bottom edge the badge goes to the other side of the pointer
            if (left + width > shown.Bounds.Right)
            {
                left = point.X - offset - width;
            }

            if (top + height > shown.Bounds.Bottom)
            {
                top = point.Y - offset - height;
            }
        }

        Position = new PixelPoint(left, top);
        if (!IsVisible)
        {
            Show();
        }
    }
}
