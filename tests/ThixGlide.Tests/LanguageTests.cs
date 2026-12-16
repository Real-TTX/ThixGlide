using System.Text.RegularExpressions;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MatDesktop;
using ThixGlide.Core.Business;
using ThixGlide.Pages;

namespace ThixGlide.Tests;

/// <summary>The tests that switch the language of the process run alone: every other test reads the German texts.</summary>
[CollectionDefinition(nameof(LanguageCollection), DisableParallelization = true)]
public sealed class LanguageCollection;

/// <summary>
/// ThixGlide in English (MatDesign docs/LANGUAGES.md, section 6): every page of the main window with the sample computers (the overview, the computers, a computer's form with
/// every tab, a new computer, the pairings and a pairing's details, the transfers, every tab of the settings, About) and the dialogs of pairing show no German text: no ä, ö,
/// ü or ß and none of the German words of <see cref="GermanWord"/>. The texts read are what a person reads or hears: the text of a text block, the content and header of a
/// control, a watermark, a tooltip, the name for a screen reader, the title, description, label and hint of MatDesktop's rows and fields. The names of the computers
/// (Wohnzimmer-PC, Büro-Laptop …) and everything else the settings and the store hold are data: <see cref="DataTexts"/>.
/// </summary>
[Collection(nameof(LanguageCollection))]
public sealed partial class LanguageTests : IDisposable
{
    /// <summary>Texts that are German on purpose: the name of a language in itself.</summary>
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) { "Deutsch" };

    private readonly TestData _data;

    public LanguageTests()
    {
        // English before the test data, so what the fresh data folder makes is made in the language of the program
        App.ApplyLanguage("en");
        _data = new TestData();
    }

    public void Dispose()
    {
        App.ApplyLanguage("de");
        _data.Dispose();
    }

    [GeneratedRegex(@"[äöüÄÖÜß]|\b(?:und|oder|nicht|kein|keine|keinen|mit|ohne|für|bei|auf|von|vom|zum|zur|der|die|das|den|dem|des|ist|sind|wird|werden|alle|Kopplung|Kopplungen|Kopplungscode|koppeln|gekoppelt|Anfrage|Anfragen|Vergleichscode|Übersicht|Anordnung|Teilen|Maus|Tastatur|Zeiger|Verzögerung|Ecken|Rand|links|rechts|oben|unten|Verbunden|Verbindung|Ausgeschaltet|Schlüssel|Sicherheit|Optionen|Einrichten|Einstellungen|Allgemein|Erweitert|Speichern|Zurück|Abbrechen|Entfernen|Hinzufügen|Ordner|Datei|Dateien|Neu|Strg|Uhr|Anmelden|Trennen|Computer koppeln|Dieser Computer)\b")]
    private static partial Regex GermanWord();

    [AvaloniaFact]
    public void Every_page_form_and_dialog_speak_english()
    {
        // a result kept once per process may have been made in German by an earlier test: English again right before looking
        App.ApplyLanguage("en");
        Assert.False(MatLanguage.IsGerman);
        SampleData.Create();
        var data = DataTexts();
        var found = new SortedSet<string>(StringComparer.Ordinal);

        void Look(Window window, string where, bool waitLonger = false)
        {
            Settle(window, waitLonger);
            foreach (var text in TextsOf(window))
            {
                if (!Allowed.Contains(text) && GermanWord().IsMatch(WithoutData(text, data)))
                {
                    found.Add($"{where}: {text}");
                }
            }
        }

        var window = new MainWindow { Width = 1280, Height = 860 };
        window.ShowFromTray();
        var status = SampleData.Status();
        window.OverviewPage.StatusOverride = status;
        window.ComputersPage.StatusOverride = status;
        Settle(window, waitLonger: true);

        window.ShowOverview();
        Look(window, "Overview", waitLonger: true);
        window.ShowComputers();
        Look(window, "Computers", waitLonger: true);
        foreach (var computer in ComputerService.List())
        {
            window.ShowComputer(computer.Id);
            foreach (var tab in window.ComputersPage.Form.Tabs.Items.OfType<TabItem>().Where(tab => tab.IsVisible))
            {
                window.ComputersPage.Form.Tabs.SelectedItem = tab;
                Look(window, $"Computer {computer.Name}, {tab.Header}");
            }
        }

        window.ComputersPage.ShowNew();
        Look(window, "New computer");
        window.ComputersPage.ShowList();

        window.ShowPairings();
        Look(window, "Pairings", waitLonger: true);
        foreach (var pairing in window.PairingsPage.Pairings.ToList())
        {
            window.PairingsPage.ShowDetails(pairing);
            Look(window, $"Pairing {pairing.Method}");
        }

        window.PairingsPage.ShowList();
        window.ShowTransfers();
        Look(window, "Transfers", waitLonger: true);

        window.ShowSettings();
        foreach (var tab in window.SettingsPage.Tabs.Items.OfType<TabItem>().Where(tab => tab.IsVisible))
        {
            window.SettingsPage.Tabs.SelectedItem = tab;
            Look(window, $"Settings, {tab.Header}");
        }

        window.ShowAbout();
        Look(window, "About");
        window.IsExiting = true;
        window.Close();

        var pair = new Dialogs.PairDialog("192.168.178.61");
        pair.Show();
        Look(pair, "Pair dialog", waitLonger: true);
        pair.ShowWaiting("Büro-Laptop", "482 913");
        Look(pair, "Pair dialog, waiting", waitLonger: true);
        pair.Close();

        PairingService.EndCode();
        var code = new Dialogs.PairingCodeDialog();
        code.Show();
        Look(code, "Pairing code dialog", waitLonger: true);
        code.Close();

        var request = new Dialogs.PairingRequestDialog(SampleData.Request());
        request.Show();
        Look(request, "Pairing request dialog", waitLonger: true);
        request.Close();
        Settle(request);

        Assert.True(found.Count == 0, "German texts in the English program:\n" + string.Join("\n", found));
    }

    [AvaloniaFact]
    public void The_setting_row_offers_the_system_deutsch_and_english_in_english()
    {
        App.ApplyLanguage("en");
        var page = new SettingsPage();
        var row = page.FindControl<MatLanguageRow>("LanguageRow")!;
        Assert.Equal(["Deutsch", "English"], row.Choice.Items.OfType<MatLanguageChoice>().Skip(1).Select(choice => choice.Label));
        Assert.StartsWith("Like the system", row.Choice.Items.OfType<MatLanguageChoice>().First().Label, StringComparison.Ordinal);
    }

    /// <summary>The data of the sample: the names, addresses and fingerprints of the computers and pairings, the request, the files of the transfers, the settings - collected, not typed.</summary>
    private static List<string> DataTexts()
    {
        var texts = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        Collect(SettingsService.Get(), texts, 0, seen);
        Collect(ComputerService.List(), texts, 0, seen);
        Collect(PairingService.List(), texts, 0, seen);
        Collect(SampleData.Request(), texts, 0, seen);
        // the files of the sample transfers (Präsentation.key, Angebot Müller.pdf) are the person's
        Collect(TransferService.List(), texts, 0, seen);
        texts.RemoveWhere(text => text.Length < 4);
        return [.. texts.OrderByDescending(text => text.Length)];
    }

    private static string WithoutData(string text, List<string> data) =>
        data.Aggregate(text, (rest, name) => rest.Replace(name, "", StringComparison.Ordinal));

    private static void Collect(object? item, HashSet<string> texts, int depth, HashSet<object> seen)
    {
        if (item is null || depth > 6)
        {
            return;
        }

        if (item is string text)
        {
            texts.Add(text);
            return;
        }

        if (item.GetType().IsValueType || !seen.Add(item))
        {
            return;
        }

        if (item is System.Collections.IEnumerable list)
        {
            foreach (var each in list)
            {
                Collect(each, texts, depth + 1, seen);
            }

            return;
        }

        foreach (var property in item.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length == 0 && !property.PropertyType.IsValueType)
            {
                Collect(property.GetValue(item), texts, depth + 1, seen);
            }
        }
    }

    private static void Settle(Window window, bool waitLonger = false)
    {
        for (var round = 0; round < (waitLonger ? 30 : 8); round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(waitLonger ? 30 : 15);
        }

        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    /// <summary>What a person reads or hears in a window, as it is drawn now.</summary>
    private static IEnumerable<string> TextsOf(Window window)
    {
        var controls = window.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible)
            .Concat(window.GetLogicalDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible))
            .Distinct();
        foreach (var control in controls)
        {
            foreach (var text in TextsOf(control))
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    yield return text.Trim();
                }
            }
        }
    }

    private static IEnumerable<string?> TextsOf(Control control)
    {
        yield return AutomationProperties.GetName(control);
        yield return ToolTip.GetTip(control) as string;
        switch (control)
        {
            case TextBlock block:
                yield return block.Text;
                break;
            case TextBox box:
                yield return box.Watermark;
                break;
            case MatSettingRow row:
                yield return row.Title;
                yield return row.Description;
                break;
            case MatFormField field:
                yield return field.Label;
                yield return field.Hint;
                break;
            case Avalonia.Controls.Primitives.HeaderedContentControl headered:
                yield return headered.Header as string;
                yield return headered.Content as string;
                break;
            case ContentControl content:
                yield return content.Content as string;
                break;
        }
    }
}
