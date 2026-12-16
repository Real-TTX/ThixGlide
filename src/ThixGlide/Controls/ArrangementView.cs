using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using ThixGlide.Core.Business;
using ThixGlide.Core.Models;

namespace ThixGlide.Controls;

/// <summary>
/// The arrangement of the computers as the person sees their desk: one tile per computer at its place of the grid (this computer marked), the
/// free places around them, and between two neighbours a bridge – green while they are connected, so the edges the pointer can glide over are
/// visible. Drag a tile to another place (a computer there swaps), double-click it to open it; its context menu (right click) asks a computer
/// that is not paired yet for a pairing, shows the pairing code of this one, opens it. One code base for the overview and the snapshots; several
/// on one page work.
/// </summary>
public sealed class ArrangementView : Border
{
    public const double TileWidth = 156;
    public const double TileHeight = 112;
    public const double Gap = 22;

    private readonly Canvas _canvas = new();
    private readonly List<(Computer Computer, Border Tile)> _tiles = [];
    private IReadOnlyList<Computer> _computers = [];
    private GlideStatus _status = GlideStatus.Stopped;
    private (int Column, int Row) _origin;
    private Border? _dragged;
    private Point _dragStart;
    private Point _tileStart;
    private bool _moved;
    private bool _rebuildAfterDrag;

    public ArrangementView()
    {
        Child = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _canvas,
        };
        AutomationProperties.SetName(this, T("Anordnung der Computer", "Arrangement of the computers"));
    }

    /// <summary>A tile was dropped on another place: the computer and its new column / row.</summary>
    public event EventHandler<(Guid ComputerId, int Column, int Row)>? Moved;

    /// <summary>A tile was double-clicked (or Enter pressed on it).</summary>
    public event EventHandler<Computer>? Activated;

    /// <summary>"Kopplung anfordern" (false) or "Mit Kopplungscode koppeln …" (true) in the context menu of a computer not paired yet.</summary>
    public event EventHandler<(Computer Computer, bool WithCode)>? PairRequested;

    /// <summary>"Kopplungscode anzeigen" in the context menu of this computer.</summary>
    public event EventHandler? CodeRequested;

    /// <summary>Dragging is off (the configuration is locked).</summary>
    public bool IsReadOnly { get; set; }

    public IReadOnlyList<(Computer Computer, Border Tile)> Tiles => _tiles;

    public void Show(IReadOnlyList<Computer> computers, GlideStatus status)
    {
        _computers = computers;
        _status = status;
        if (_dragged is not null)
        {
            // a tile is being dragged: drawn again when it is dropped (else the tile under the pointer would vanish)
            _rebuildAfterDrag = true;
            return;
        }

        Build();
    }

    /// <summary>The place of a point of the canvas in the grid.</summary>
    public (int Column, int Row) CellAt(Point point) => (
        _origin.Column + (int)Math.Floor((point.X + Gap / 2) / (TileWidth + Gap)),
        _origin.Row + (int)Math.Floor((point.Y + Gap / 2) / (TileHeight + Gap)));

    private void Build()
    {
        _canvas.Children.Clear();
        _tiles.Clear();
        var computers = _computers.Count > 0 ? _computers : [];
        var minColumn = computers.Count > 0 ? computers.Min(computer => computer.Column) - 1 : -1;
        var maxColumn = computers.Count > 0 ? computers.Max(computer => computer.Column) + 1 : 1;
        var minRow = computers.Count > 0 ? computers.Min(computer => computer.Row) - 1 : -1;
        var maxRow = computers.Count > 0 ? computers.Max(computer => computer.Row) + 1 : 1;
        _origin = (minColumn, minRow);
        _canvas.Width = (maxColumn - minColumn + 1) * (TileWidth + Gap) - Gap;
        _canvas.Height = (maxRow - minRow + 1) * (TileHeight + Gap) - Gap;

        // the free places next to a computer: where a tile can go
        for (var row = minRow; row <= maxRow; row++)
        {
            for (var column = minColumn; column <= maxColumn; column++)
            {
                if (computers.Any(computer => computer.Column == column && computer.Row == row) ||
                    !computers.Any(computer => Math.Abs(computer.Column - column) + Math.Abs(computer.Row - row) == 1))
                {
                    continue;
                }

                var slot = new Rectangle
                {
                    Width = TileWidth,
                    Height = TileHeight,
                    RadiusX = MatTokens.Size.RadiusLg,
                    RadiusY = MatTokens.Size.RadiusLg,
                    StrokeThickness = 1.5,
                    StrokeDashArray = [4, 4],
                }.Use(Shape.StrokeProperty, "Mat.Border");
                Place(slot, column, row);
                _canvas.Children.Add(slot);
            }
        }

        // the bridges between neighbours
        foreach (var computer in computers)
        {
            foreach (var edge in new[] { ScreenEdge.Right, ScreenEdge.Bottom })
            {
                var (column, row) = Arrangement.Step(computer.Column, computer.Row, edge);
                if (computers.FirstOrDefault(other => other.Column == column && other.Row == row) is not { } neighbor)
                {
                    continue;
                }

                var live = IsLive(computer) && IsLive(neighbor) && computer.IsEnabled && neighbor.IsEnabled;
                var bridge = new Border
                {
                    Width = edge == ScreenEdge.Right ? Gap + 8 : 26,
                    Height = edge == ScreenEdge.Right ? 26 : Gap + 8,
                    CornerRadius = new CornerRadius(6),
                }.Use(BackgroundProperty, live ? "Mat.Success" : "Mat.Border");
                var left = (computer.Column - _origin.Column) * (TileWidth + Gap);
                var top = (computer.Row - _origin.Row) * (TileHeight + Gap);
                Canvas.SetLeft(bridge, edge == ScreenEdge.Right ? left + TileWidth - 4 : left + TileWidth / 2 - 13);
                Canvas.SetTop(bridge, edge == ScreenEdge.Right ? top + TileHeight / 2 - 13 : top + TileHeight - 4);
                ToolTip.SetTip(bridge, live ? F("Die Maus gleitet zwischen „{0}“ und „{1}“", "The mouse glides between “{0}” and “{1}”", computer.Name, neighbor.Name) : T("Noch nicht verbunden", "Not connected yet"));
                _canvas.Children.Add(bridge);
            }
        }

        foreach (var computer in computers)
        {
            var tile = Tile(computer);
            Place(tile, computer.Column, computer.Row);
            _canvas.Children.Add(tile);
            _tiles.Add((computer, tile));
        }
    }

    /// <summary>This computer is "live" while sharing, another one while connected.</summary>
    private bool IsLive(Computer computer) =>
        ComputerService.IsSelf(computer) ? _status.IsRunning : _status.Links.Any(link => link.ComputerId == computer.Id);

    private Border Tile(Computer computer)
    {
        var isSelf = ComputerService.IsSelf(computer);
        var mouseHere = isSelf ? _status.Mode != GlideMode.Sending : _status.ActiveComputerId == computer.Id && _status.Mode == GlideMode.Sending;
        // the state as a symbol in the corner (the words are in the tooltip – they did not fit into a tile)
        var badge = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -4, -4, 0),
            Child = new MatIcon { Icon = Texts.ComputerStateIcon(computer, _status), Size = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                .Use(MatIcon.ForegroundProperty, Texts.ComputerStateToken(computer, _status)),
        }.Use(BackgroundProperty, "Mat.Surface");
        var icon = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new MatIcon { Icon = Texts.PlatformIcon(computer.Platform), Size = 34 }.Use(MatIcon.ForegroundProperty, isSelf ? "Mat.AccentText" : "Mat.Text"),
            },
        };
        if (mouseHere)
        {
            icon.Children.Add(new MatIcon { Icon = "arrow-up", Size = 14, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -10, -2) }
                .Use(MatIcon.ForegroundProperty, "Mat.AccentText"));
        }

        var tile = new Border
        {
            Width = TileWidth,
            Height = TileHeight,
            Padding = new Thickness(10, 10),
            CornerRadius = new CornerRadius(MatTokens.Size.RadiusLg),
            BorderThickness = new Thickness(isSelf ? 2 : 1),
            Cursor = IsReadOnly ? Cursor.Default : new Cursor(StandardCursorType.SizeAll),
            Focusable = true,
            Opacity = computer.IsEnabled ? 1 : 0.55,
            Child = new Grid
            {
                Children =
                {
                    new StackPanel
                    {
                        Spacing = 6,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            icon,
                            new TextBlock { Text = computer.Name, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                        },
                    },
                    badge,
                },
            },
        }.Use(BackgroundProperty, isSelf ? "Mat.AccentSoft" : "Mat.Surface2").Use(BorderBrushProperty, isSelf ? "Mat.Accent" : "Mat.Border");
        AutomationProperties.SetName(tile, $"{computer.Name}, {Texts.ComputerState(computer, _status)}");
        ToolTip.SetTip(tile, Info(computer, isSelf));
        ToolTip.SetShowDelay(tile, 250);
        tile.ContextMenu = Menu(computer, isSelf);

        tile.PointerPressed += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                Activated?.Invoke(this, computer);
                e.Handled = true;
                return;
            }

            if (IsReadOnly || !e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed)
            {
                return;
            }

            _dragged = tile;
            _dragStart = e.GetPosition(_canvas);
            _tileStart = new Point(Canvas.GetLeft(tile), Canvas.GetTop(tile));
            _moved = false;
            e.Pointer.Capture(tile);
            tile.ZIndex = 10;
            e.Handled = true;
        };
        tile.PointerMoved += (_, e) =>
        {
            if (_dragged != tile)
            {
                return;
            }

            var delta = e.GetPosition(_canvas) - _dragStart;
            if (!_moved && Math.Abs(delta.X) + Math.Abs(delta.Y) < 6)
            {
                return;
            }

            _moved = true;
            Canvas.SetLeft(tile, _tileStart.X + delta.X);
            Canvas.SetTop(tile, _tileStart.Y + delta.Y);
        };
        tile.PointerReleased += (_, e) =>
        {
            if (_dragged != tile)
            {
                return;
            }

            _dragged = null;
            e.Pointer.Capture(null);
            tile.ZIndex = 0;
            if (!_moved)
            {
                RebuildIfAsked();
                return;
            }

            var center = new Point(Canvas.GetLeft(tile) + TileWidth / 2, Canvas.GetTop(tile) + TileHeight / 2);
            var (column, row) = CellAt(new Point(center.X - TileWidth / 2, center.Y - TileHeight / 2));
            if (column == computer.Column && row == computer.Row)
            {
                Place(tile, column, row);
                RebuildIfAsked();
                return;
            }

            Moved?.Invoke(this, (computer.Id, column, row));
            RebuildIfAsked();
        };
        tile.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Activated?.Invoke(this, computer);
                e.Handled = true;
            }
        };
        return tile;
    }

    /// <summary>
    /// The tooltip of a tile: the name, the state in words (with its colour), system and address, paired or not, the round trip, what goes along,
    /// and what the mouse can do with the tile.
    /// </summary>
    private Control Info(Computer computer, bool isSelf)
    {
        var link = _status.Links.FirstOrDefault(connected => connected.ComputerId == computer.Id);
        var lines = new List<string>();
        var where = string.Join(" · ", new[] { Texts.PlatformName(computer.Platform), computer.Addresses.FirstOrDefault() ?? "" }.Where(part => part.Length > 0));
        lines.Add(where);
        if (isSelf)
        {
            lines.Add(_status.IsPaused ? T("Pausiert: nichts gleitet herüber oder hinüber", "Paused: nothing glides in or out") : T("Dieser Computer", "This computer"));
        }
        else
        {
            lines.Add(!computer.HasKey ? T("Noch nicht gekoppelt", "Not paired yet") : PairingService.IsTrusted(computer.Fingerprint) ? T("Gekoppelt", "Paired") : T("Nicht gekoppelt", "Not paired"));
            if (link?.RoundTrip is { } roundTrip)
            {
                lines.Add(F("Antwortzeit {0:0} ms", "Response time {0:0} ms", roundTrip));
            }

            var along = new[] { computer.ShareClipboard ? T("Zwischenablage", "Clipboard") : "", computer.ShareFiles ? T("Dateien", "Files") : "" }.Where(part => part.Length > 0).ToList();
            lines.Add(along.Count > 0 ? F("Geht mit: {0}", "Goes along: {0}", string.Join(", ", along)) : T("Nur Maus und Tastatur", "Only mouse and keyboard"));
        }

        var panel = new StackPanel
        {
            Spacing = 3,
            MaxWidth = 320,
            Children =
            {
                new TextBlock { Text = computer.Name, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new MatIcon { Icon = Texts.ComputerStateIcon(computer, _status), Size = 14, VerticalAlignment = VerticalAlignment.Center }
                            .Use(MatIcon.ForegroundProperty, Texts.ComputerStateToken(computer, _status)),
                        new TextBlock { Text = Texts.ComputerState(computer, _status), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center },
                    },
                },
            },
        };
        foreach (var line in lines.Where(line => line.Length > 0))
        {
            panel.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap }.Use(TextBlock.ForegroundProperty, "Mat.TextMuted"));
        }

        if (!IsReadOnly)
        {
            panel.Children.Add(new TextBlock { Text = T("Ziehen zum Verschieben · Doppelklick öffnet · Rechtsklick für mehr", "Drag to move · double-click opens · right-click for more"), TextWrapping = TextWrapping.Wrap, FontSize = MatTokens.Type.FsXs, Margin = new Thickness(0, 4, 0, 0) }
                .Use(TextBlock.ForegroundProperty, "Mat.TextMuted"));
        }

        return panel;
    }

    /// <summary>The context menu of a tile: pair (a computer not paired yet), the pairing code (this computer), open.</summary>
    private ContextMenu Menu(Computer computer, bool isSelf)
    {
        var menu = new ContextMenu();
        var canPair = !IsReadOnly && SettingsService.Get().IsSharingEnabled && !AccessPolicy.IsNetworkDisabled;
        if (isSelf)
        {
            menu.Items.Add(Item("key", T("Kopplungscode anzeigen", "Show pairing code"), canPair, () => CodeRequested?.Invoke(this, EventArgs.Empty)));
        }
        else if (!PairingService.IsTrusted(computer.Fingerprint))
        {
            var reachable = canPair && computer.Addresses.Count > 0;
            menu.Items.Add(Item("link", T("Kopplung anfordern", "Request pairing"), reachable, () => PairRequested?.Invoke(this, (computer, false))));
            menu.Items.Add(Item("key", T("Mit Kopplungscode koppeln …", "Pair with a pairing code …"), reachable, () => PairRequested?.Invoke(this, (computer, true))));
        }

        if (menu.Items.Count > 0)
        {
            menu.Items.Add(new Separator());
        }

        menu.Items.Add(Item("edit", T("Öffnen", "Open"), true, () => Activated?.Invoke(this, computer)));
        return menu;
    }

    /// <summary>One entry of a context menu, with its icon.</summary>
    public static MenuItem Item(string icon, string text, bool enabled, Action action)
    {
        var item = new MenuItem { Header = text, Icon = new MatIcon { Icon = icon, Size = 16 }, IsEnabled = enabled };
        AutomationProperties.SetName(item, text);
        item.Click += (_, _) => action();
        return item;
    }

    private void RebuildIfAsked()
    {
        if (_rebuildAfterDrag)
        {
            _rebuildAfterDrag = false;
            Build();
        }
    }

    private void Place(Control control, int column, int row)
    {
        Canvas.SetLeft(control, (column - _origin.Column) * (TileWidth + Gap));
        Canvas.SetTop(control, (row - _origin.Row) * (TileHeight + Gap));
    }
}
