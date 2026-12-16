using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using MatDesktop;
using ThixGlide.Controls;
using ThixGlide.Core.Business;
using ThixGlide.Core.Models;
using ThixGlide.Core.Platform;

namespace ThixGlide.Pages;

/// <summary>
/// "Übertragungen": the queue of files between the computers – received (dragged over the edge and let go here, or copied there) and sent –
/// with how far each one is, where it landed, and why one failed. The toolbar above (search, filter, sort), the actions below
/// (Im Ordner zeigen, Abbrechen … Erledigte entfernen). Live: a running transfer moves on while the page is open.
/// </summary>
public sealed class TransfersPage : UserControl, IGlidePage
{
    private static string[] Filters => [T("Alle", "All"), T("Empfangen", "Received"), T("Gesendet", "Sent"), T("Laufend", "Running"), T("Mit Fehler", "Failed")];
    private static string[] Sorts => [T("Neueste zuerst", "Newest first"), T("Nach Name", "By name"), T("Nach Größe", "By size")];

    private readonly ListToolbar _toolbar = new(T("Übertragungen suchen", "Search transfers"), Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _revealButton = PageLayout.Primary("folder-open", T("Im Ordner zeigen", "Show in folder"));
    private readonly Button _cancelButton = PageLayout.Button("stop", T("Abbrechen", "Cancel"));
    private readonly Button _clearButton = PageLayout.Delete(T("Erledigte entfernen", "Remove finished"));
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private IReadOnlyList<TransferInfo> _transfers = [];

    public TransfersPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn(T("Dateien", "Files"), new GridLength(3, GridUnitType.Star), row => DataTable.TwoLines(Title((TransferInfo)row), Where((TransferInfo)row), Icon((TransferInfo)row))),
            new TableColumn(T("Art", "Kind"), new GridLength(140), row => DataTable.Badge(KindName((TransferInfo)row))),
            new TableColumn(T("Größe", "Size"), new GridLength(120), row => DataTable.Text(Ui.FormatSize(((TransferInfo)row).TotalBytes), muted: true), HorizontalAlignment.Right),
            new TableColumn(T("Stand", "Status"), new GridLength(230), row => StateCell((TransferInfo)row)),
        ], T("Übertragungen", "Transfers"))
        {
            KeyOf = row => ((TransferInfo)row).Id,
            EmptyText = T("Noch nichts übertragen. Dateien mit gedrückter Maustaste über den Rand zum anderen Computer ziehen und dort loslassen – " +
                        "sie landen auf dem Desktop oder im Ordner unter dem Zeiger, sonst in „Downloads“. Kopierte Dateien gehen mit der Zwischenablage mit.",
                        "Nothing transferred yet. Drag files over the edge to the other computer with the mouse button held down and let go there – " +
                        "they land on the desktop or in the folder under the pointer, else in “Downloads”. Copied files go along with the clipboard."),
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) => Reveal((TransferInfo)row);
        _toolbar.Changed += (_, _) => Show();
        _revealButton.Click += (_, _) =>
        {
            if (Selected() is { } transfer)
            {
                Reveal(transfer);
            }
        };
        _cancelButton.Click += (_, _) =>
        {
            foreach (var transfer in _table.SelectedItems.Cast<TransferInfo>().Where(transfer => !transfer.IsFinished))
            {
                TransferService.Cancel(transfer.Id);
            }
        };
        _clearButton.Click += (_, _) =>
        {
            TransferService.ClearFinished();
            _message.Hide();
            Load();
        };
        _refresh.Tick += (_, _) =>
        {
            _refresh.Stop();
            Load();
        };
        TransferService.Changed += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!_refresh.IsEnabled)
            {
                _refresh.Start();
            }
        });
        Content = PageLayout.List(T("Übertragungen", "Transfers"),
            T("Dateien, die über den Rand gezogen oder kopiert wurden – empfangen und gesendet. Der empfangende Computer legt sie dort ab, wo die Maustaste " +
            "losgelassen wurde: auf dem Desktop, im Ordner unter dem Zeiger, sonst in „Downloads“.",
            "Files dragged over the edge or copied – received and sent. The receiving computer puts them where the mouse button " +
            "was let go: on the desktop, in the folder under the pointer, else in “Downloads”."),
            _toolbar, _message, _table, new ActionBar { Children = { _revealButton, _cancelButton, _clearButton } }, _count);
        Load();
    }

    public ListToolbar Toolbar => _toolbar;

    public DataTable Table => _table;

    public InfoBar Message => _message;

    public Button RevealButton => _revealButton;

    public Button CancelButton => _cancelButton;

    public Button ClearButton => _clearButton;

    public IReadOnlyList<TransferInfo> Transfers => _transfers;

    public void Refresh() => Load();

    /// <summary>"Bericht.pdf", "3 Dateien (Bericht.pdf …)", "Bild aus der Zwischenablage".</summary>
    internal static string Title(TransferInfo transfer) => transfer.Kind == TransferKind.ClipboardImage
        ? T("Bild aus der Zwischenablage", "Image from the clipboard")
        : transfer.FileCount <= 1 ? transfer.Title : F("{0} Dateien ({1} …)", "{0} files ({1} …)", Ui.FormatCount(transfer.FileCount), transfer.Title);

    /// <summary>"von MacBook Air · auf den Desktop", "an MacBook Air".</summary>
    internal static string Where(TransferInfo transfer)
    {
        if (transfer.Direction == TransferDirection.Upload)
        {
            return F("an {0}", "to {0}", transfer.ComputerName);
        }

        var into = transfer.Kind == TransferKind.Drop && transfer.Folder is { } folder ? $" · {FolderName(folder)}" : transfer.Kind == TransferKind.Drop ? "" : T(" · in die Zwischenablage", " · to the clipboard");
        return F("von {0}{1}", "from {0}{1}", transfer.ComputerName, into);
    }

    /// <summary>"auf den Desktop", "in „Downloads“", "in „Projekte“".</summary>
    internal static string FolderName(string folder) =>
        string.Equals(Path.TrimEndingDirectorySeparator(folder), Path.TrimEndingDirectorySeparator(DropFolder.Desktop), StringComparison.OrdinalIgnoreCase)
            ? T("auf den Desktop", "on the desktop")
            : F("in „{0}“", "in “{0}”", Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)));

    internal static string KindName(TransferInfo transfer) => (transfer.Direction, transfer.Kind) switch
    {
        (TransferDirection.Download, TransferKind.Drop) => T("Empfangen", "Received"),
        (TransferDirection.Upload, TransferKind.Drop) => T("Gesendet", "Sent"),
        _ => T("Zwischenablage", "Clipboard"),
    };

    /// <summary>"Läuft · 45 % · 12 MB von 40 MB", "Fertig · 14:02", "Fehler: …", "Wartet …".</summary>
    internal static string StateText(TransferInfo transfer) => transfer.State switch
    {
        TransferState.Waiting => T("Wartet …", "Waiting …"),
        TransferState.Running => F("{0:0} % · {1} von {2}", "{0:0}% · {1} of {2}", Math.Floor(transfer.Progress * 100), Ui.FormatSize(transfer.DoneBytes), Ui.FormatSize(transfer.TotalBytes)),
        TransferState.Done => F("Fertig · {0}", "Done · {0}", Ui.FormatTime(transfer.EndedAt ?? transfer.StartedAt)),
        TransferState.Canceled => T("Abgebrochen", "Canceled"),
        _ => F("Fehler: {0}", "Error: {0}", transfer.Message),
    };

    private static string Icon(TransferInfo transfer) => transfer.Kind == TransferKind.ClipboardImage ? "image"
        : transfer.Direction == TransferDirection.Download ? "download" : "upload";

    private static Control StateCell(TransferInfo transfer)
    {
        var text = DataTable.Text(StateText(transfer), muted: transfer.State != TransferState.Failed);
        text.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(text, StateText(transfer));
        if (transfer.State != TransferState.Running)
        {
            if (transfer.State == TransferState.Failed)
            {
                text.Use(TextBlock.ForegroundProperty, "Mat.DangerText");
            }

            return text;
        }

        return new StackPanel
        {
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { new ProgressBar { Minimum = 0, Maximum = 1, Value = transfer.Progress, MinWidth = 0, Height = 6 }, text },
        };
    }

    private void Reveal(TransferInfo transfer)
    {
        if (!TransferService.Reveal(transfer.Id))
        {
            _message.Show(T("Die Dateien sind dort nicht mehr – verschoben oder gelöscht.", "The files are no longer there – moved or deleted."), InfoSeverity.Warning);
        }
    }

    private void Load()
    {
        _transfers = TransferService.List();
        Show();
    }

    private void Show()
    {
        IEnumerable<TransferInfo> shown = _transfers.Where(transfer => _toolbar.Matches(Title(transfer), transfer.ComputerName, transfer.Folder ?? ""));
        shown = _toolbar.FilterIndex switch
        {
            1 => shown.Where(transfer => transfer.Direction == TransferDirection.Download),
            2 => shown.Where(transfer => transfer.Direction == TransferDirection.Upload),
            3 => shown.Where(transfer => !transfer.IsFinished),
            4 => shown.Where(transfer => transfer.State == TransferState.Failed),
            _ => shown,
        };
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderBy(Title, StringComparer.CurrentCultureIgnoreCase),
            2 => shown.OrderByDescending(transfer => transfer.TotalBytes),
            _ => shown.OrderByDescending(transfer => transfer.StartedAt),
        };
        var list = shown.ToList();
        _table.Items = list.Cast<object>().ToList();
        var running = _transfers.Count(transfer => !transfer.IsFinished);
        var counted = list.Count == _transfers.Count
            ? Texts.Count(_transfers.Count, T("Übertragung", "transfer"), T("Übertragungen", "transfers"))
            : F("{0} von {1} Übertragungen", "{0} of {1} transfers", list.Count, _transfers.Count);
        _count.Text = running > 0 ? F("{0} · {1} laufen", "{0} · {1} running", counted, running) : counted;
        UpdateActions();
    }

    private TransferInfo? Selected() => _table.SelectedItems.Count == 1 ? _table.SelectedItem as TransferInfo : null;

    private void UpdateActions()
    {
        var selected = _table.SelectedItems.Cast<TransferInfo>().ToList();
        _revealButton.IsEnabled = Selected() is { } one && (one.Paths.Count > 0 || one.Folder is not null) && one.Kind == TransferKind.Drop;
        _cancelButton.IsEnabled = selected.Any(transfer => !transfer.IsFinished);
        _clearButton.IsEnabled = _transfers.Any(transfer => transfer.IsFinished);
    }
}
