using System.Diagnostics;
using LinpackOC.Controls;
using LinpackOC.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace LinpackOC;

/// <summary>Runs the official PYPrime 2.2 memory-latency benchmark and judges the result.</summary>
public sealed partial class PrimePage : Page
{
    sealed record Mode(string Name, string Size, int Runs);

    static readonly Mode[] Modes = [new("Schnell", "1B", 3), new("Standard", "2B", 7), new("Hohe Last", "32B", 1)];
    const ulong MemoryMargin = 1UL << 30;
    const double SpreadLimit = 2.0;     // % (standard deviation / mean) above which the timing is disturbed
    const double StartLimit = 45;       // s until the first progress line, else PYPrime could not start

    readonly PyPrime pyprime = new();
    readonly History history = AppState.History;
    readonly Settings settings = AppState.Settings;
    readonly Stopwatch quiet = new();
    // no sensor readings here: reading the clock of the pinned core stalls it and slows PYPrime down,
    // so this timer only watches for a hang
    readonly DispatcherTimer hangTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly string cpuName = SystemInfo.CpuName;

    bool running, stopRequested, hung, started, record, exeMissing;
    string? error;
    string layoutKey = "";

    // ---- state of the current run
    RunRecord run = new();
    Mode mode = Modes[1];
    int lp, core;
    readonly List<double> times = [];
    int invalidRun;
    RunRecord? shown;

    public PrimePage()
    {
        InitializeComponent();
        CpuText.Text = cpuName;
        VersionText.Text = $"Linpack OC {SystemInfo.AppVersion}";
        (lp, core) = PyPrime.BestCore();
        CoreText.Text = $"PYPrime 2.2 · Kern {core} – Ausführung";
        CoreCheck.Set(State.Idle, $"Kern {core}", "Von Windows ausgewählter schnellster Kern");
        ModeBar.SelectedItem = ModeBar.Items[Math.Clamp(settings.PrimeMode, 0, Modes.Length - 1)];
        RunChart.XLabel = x => $"Durchlauf {x:0}";
        HistoryChart.Value = r => r.Seconds;
        HistoryChart.Describe = r => $"{r.SecondsText} s ({r.SizeText})\n{r.CoreLabel}";
        SetVerdict(State.Idle, VerdictTitle.Text, VerdictDetail.Text);
        hangTimer.Tick += (_, _) => CheckHang();
        SizeChanged += (_, e) => ApplyLayout(e.NewSize.Width);
        ShowMode();
        Loaded += (_, _) =>
        {
            if (!File.Exists(PyPrime.ExePath))
            {
                exeMissing = true;
                RunButton.IsEnabled = false;
                ShowNotice(InfoBarSeverity.Error, "PYPrime wurde nicht gefunden",
                    "PYPrime.exe fehlt. Prüfen Sie, ob Ihre Sicherheitssoftware die Datei unter Quarantäne gestellt hat, und installieren Sie die Anwendung gegebenenfalls neu.");
            }
            if (Args.Contains("--prime") && Args.Contains("--run")) _ = RunAsync();
        };
    }

    static string[] Args => Environment.GetCommandLineArgs();

    Mode Selected => Modes[Math.Max(0, ModeBar.Items.IndexOf(ModeBar.SelectedItem))];

    public bool IsRunning => running;

    /// <summary>Raised when a test starts or ends, so the window can lock the test switcher.</summary>
    public event Action? RunningChanged;

    public void Stop()
    {
        stopRequested = true;
        pyprime.Kill();
        History.ClearRunning();
    }

    public void ShowCrash(RunRecord crash)
    {
        PhaseText.Text = "Der PC ist beim letzten Test abgestürzt";
        shown = crash;
        SetVerdict(State.Fail, "Instabil: Der PC ist während des letzten Tests abgestürzt",
            $"Der PC ist beim PYPrime-Test {crash.Size} am {crash.Time:dd.MM HH:mm} abgestürzt: {crash.Summary} Lockern Sie die Speicher-OC-Einstellungen. (Dies gilt auch bei einem manuell ausgelösten Reset.)");
        ShowMode();
    }

    void ShowNotice(InfoBarSeverity severity, string title, string message)
    {
        NoticeBar.Severity = severity;
        NoticeBar.Title = title;
        NoticeBar.Message = message;
        NoticeBar.IsOpen = true;
    }

    // ---------------------------------------------------------------- layout

    void ApplyLayout(double width)
    {
        double content = Math.Min(width, Root.MaxWidth) - Root.Padding.Left - Root.Padding.Right;
        bool wide = content >= 1000;
        double right = wide ? content - 340 - 16 : content;
        int checkCols = right >= 700 ? 4 : 2, historyCols = content >= 900 ? 2 : 1;

        string key = $"{wide}{checkCols}{historyCols}";
        if (key == layoutKey) return;
        layoutKey = key;

        LeftColumn.Width = wide ? new GridLength(340) : new GridLength(1, GridUnitType.Star);
        RightColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Root.ColumnSpacing = wide ? 16 : 0;
        Grid.SetColumnSpan(Hero, wide ? 1 : 2);
        Grid.SetRow(Results, wide ? 1 : 2);
        Grid.SetColumn(Results, wide ? 1 : 0);
        Grid.SetColumnSpan(Results, wide ? 1 : 2);
        Results.Margin = new Thickness(0, wide ? 0 : 16, 0, 0);

        Arrange(CheckGrid, [ValidCheck, SpreadCheck, CoreCheck, WheaCheck], checkCols);
        Arrange(ChartGrid, [RunCard], 1);
        Arrange(HistoryGrid, [HistoryChart, HistoryTable], historyCols);
    }

    static void Arrange(Grid grid, UIElement[] items, int cols)
    {
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        for (int c = 0; c < cols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int r = 0; r < (items.Length + cols - 1) / cols; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < items.Length; i++)
        {
            Grid.SetRow((FrameworkElement)items[i], i / cols);
            Grid.SetColumn((FrameworkElement)items[i], i % cols);
        }
    }

    // ---------------------------------------------------------------- controls

    async void RunButton_Click(object sender, RoutedEventArgs e)
    {
        if (running) Stop();
        else await RunAsync();
    }

    void ModeBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        int index = ModeBar.Items.IndexOf(ModeBar.SelectedItem);
        if (index >= 0 && settings.PrimeMode != index)
        {
            settings.PrimeMode = index;
            settings.Save();
        }
        ShowMode();
    }

    async void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = Dialog("Möchten Sie den PYPrime-Verlauf löschen?", "Der Zeitverlauf und der persönliche Bestwert werden gelöscht. Der LINPACK-Verlauf bleibt erhalten.", "Löschen", "Abbrechen");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        history.Clear(RunRecord.PyPrime);
        ShowMode();
    }

    void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (shown != null) Copy(shown);
    }

    void CopyRun_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RunRecord r) Copy(r);
    }

    async void DeleteRun_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not RunRecord r || running) return;
        var dialog = Dialog("Möchten Sie diesen Eintrag löschen?", $"{r.TimeText} – PYPrime {r.SizeText} ({r.VerdictText}, {r.SecondsText} s)", "Löschen", "Abbrechen");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        history.Remove(r);
        ShowMode();
    }

    void Copy(RunRecord r)
    {
        var data = new DataPackage();
        data.SetText(r.ToShareText(cpuName, SystemInfo.AppVersion));
        Clipboard.SetContent(data);
        ShowNotice(InfoBarSeverity.Success, "Kopiert", "Das Testergebnis wurde in die Zwischenablage kopiert.");
    }

    async void HelpButton_Click(object sender, RoutedEventArgs e)
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Margin = new Thickness(0, 0, 20, 0), Text = string.Join("\n\n",
                "PYPrime misst die Speicherleistung anhand der Zeit, die für Primzahlberechnungen benötigt wird. Das Ergebnis hängt vor allem von der Speicherlatenz (Takt und Timings) ab und eignet sich daher zum Vergleich von Speicher-OC und Timing-Anpassungen. Kürzere Laufzeiten sind besser; verwendet wird nur ein CPU-Kern.",
                "Diese Anwendung führt das offizielle PYPrime 2.2 unverändert aus. Die Laufzeiten sind daher mit veröffentlichten PYPrime-2.2-Ergebnissen vergleichbar. Verwenden Sie für Vergleiche den Modus „Standard“ (2B, 7 Durchläufe; Standardeinstellung von PYPrime).",
                "Schnell: 1B in 3 Durchläufen. Hohe Last: 32B in einem Durchlauf (benötigt etwa 4 GB Arbeitsspeicher und dauert länger).",
                "Verwendeter Kern: Der von Windows als schnellste eingestufte Kern (bei Ryzen ein bevorzugter Kern, bei Intel ein P-Kern) wird fest zugewiesen. Die Prozesspriorität wird auf „Hoch“ gesetzt. Dies entspricht der Empfehlung des PYPrime-Autors.",
                "Bewertung: Geprüft werden die Richtigkeit jedes Ergebnisses (der gefundenen größten Primzahl), von Windows protokollierte Hardwarefehler sowie Abstürze von PC oder PYPrime. Bei stark schwankenden Laufzeiten wird das Ergebnis als „Prüfung erforderlich“ markiert, da möglicherweise andere Anwendungen die Messung beeinflusst haben.",
                "Hinweis: PYPrime ist ein Kurzbenchmark und garantiert keine Speicherstabilität. Prüfen Sie Speichereinstellungen zusätzlich mit einem längeren Speichertest.",
                "PYPrime ist eine von Jaakko P. unter der MIT-Lizenz veröffentlichte Software (github.com/mbntr/PYPrime-2.x)."),
        };
        var dialog = Dialog("Über PYPrime", null, null, "Schließen");
        dialog.Content = new ScrollViewer { Content = text, MaxHeight = 460 };
        await dialog.ShowAsync();
    }

    void DataFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(SystemInfo.DataFolder);
        Open(SystemInfo.DataFolder);
    }

    void Licenses_Click(object sender, RoutedEventArgs e) => Open(Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt"));

    void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            ShowNotice(InfoBarSeverity.Warning, "Kann nicht geöffnet werden", path);
        }
    }

    ContentDialog Dialog(string title, string? content, string? primary, string close) => new()
    {
        XamlRoot = XamlRoot, Title = title, Content = content, PrimaryButtonText = primary ?? "", CloseButtonText = close,
        DefaultButton = primary != null ? ContentDialogButton.Primary : ContentDialogButton.Close,
        RequestedTheme = ActualTheme,
    };

    void ShowMode()
    {
        if (ModeText == null || HistoryChart == null || ModeBar.SelectedItem == null) return;   // during InitializeComponent
        var m = Selected;
        ulong need = PyPrime.SieveBytes(m.Size);
        var parts = new List<string>();
        if (history.LastPrime(m.Size) is { } last) parts.Add($"ca. {last.RunTimes.Average() * m.Runs + 2:0}s");
        parts.Add($"{m.Size} × {m.Runs} Durchläufe");
        parts.Add(need >= 1UL << 30 ? $"Speicher {need / 1e9:0.0} GB" : $"Speicher {need / 1e6:0} MB");
        if (need + MemoryMargin > SystemInfo.AvailableMemory) parts.Add("Nicht genügend freier Arbeitsspeicher");
        ModeText.Text = string.Join(" · ", parts);
        if (!running)
        {
            double best = history.BestPrime(m.Size);
            BestText.Text = best > 0 ? $"{m.Size} – persönlicher Bestwert {best:0.000} s" : "";
        }
        HistoryNote.Text = $"{m.Name} · {m.Size} · s (niedriger ist schneller, × = instabil)";
        HistoryChart.Show(history.Runs.Where(r => r.IsPyPrime && r.Size == m.Size));
        HistoryList.ItemsSource = history.Runs.Where(r => r.IsPyPrime).Reverse().ToList();
        ClearButton.IsEnabled = history.Runs.Any(r => r.IsPyPrime) && !running;
        CopyButton.Visibility = shown != null && !running ? Visibility.Visible : Visibility.Collapsed;
    }

    CheckTile[] Checks => [ValidCheck, SpreadCheck, WheaCheck];

    // ---------------------------------------------------------------- run

    async Task<bool> ConfirmAsync(Mode m)
    {
        if (!settings.CautionAccepted)
        {
            var dialog = Dialog("Vor dem Test", string.Join("\n\n",
                "Der Test belastet CPU und Arbeitsspeicher. Bei instabilen OC-Einstellungen kann der PC einfrieren oder unerwartet neu starten.",
                "Speichern Sie alle geöffneten Dateien, bevor Sie den Test starten.",
                "Diese Anwendung zeigt keine Temperaturen an. Wenn Sie Zweifel an der Kühlung haben, überwachen Sie die Temperaturen während des Tests mit einem separaten Tool."),
                "Verstanden – starten", "Abbrechen");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
            settings.CautionAccepted = true;
            settings.Save();
        }
        ulong need = PyPrime.SieveBytes(m.Size) + MemoryMargin, free = SystemInfo.AvailableMemory;
        if (need > free)
        {
            await Dialog("Nicht genügend freier Arbeitsspeicher",
                $"PYPrime {m.Size} benötigt etwa {need / 1e9:0.0} GB freien Arbeitsspeicher; verfügbar sind derzeit {free / 1e9:0.0} GB. Schließen Sie andere Anwendungen oder wählen Sie einen kleineren Testmodus.",
                null, "Schließen").ShowAsync();
            return false;
        }
        return true;
    }

    async Task RunAsync()
    {
        if (running || exeMissing) return;
        var m = Selected;
        // test hook: a tiny size that does not stress the PC; not recorded
        bool light = Args.Contains("--light");
        if (light) m = m with { Size = "32M", Runs = 3 };
        else if (!await ConfirmAsync(m)) return;
        if (running) return;
        running = true;
        RunningChanged?.Invoke();
        record = !light && !Args.Contains("--no-record");
        NoticeBar.IsOpen = false;
        Begin(m);

        int exit;
        try { exit = await pyprime.RunAsync(m.Size, m.Runs, lp, OnEvent, () => Stage("PYPrime wird vorbereitet")); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { exit = -1; error ??= "start"; }

        History.ClearRunning();
        hangTimer.Stop();
        quiet.Stop();
        if (stopRequested && error == null && !hung) Cancelled();
        else
        {
            PhaseText.Text = "Hardwarefehler werden geprüft";
            await Task.Delay(1500);
            var whea = await Task.Run(() => SystemInfo.HardwareErrorsSince(run.Time));
            Finish(exit, whea);
        }
        running = false;
        RunningChanged?.Invoke();
        RunButton.Content = "Test starten";
        RunButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        ModeBar.IsEnabled = true;
        Progress.Opacity = 0;
        if (history.Problem is { } problem) ShowNotice(InfoBarSeverity.Warning, "Verlauf", problem);
        ShowMode();
    }

    void Stage(string text)
    {
        if (record) History.MarkRunning(run, text);
    }

    void Begin(Mode m)
    {
        mode = m;
        stopRequested = hung = started = false;
        error = null;
        invalidRun = 0;
        times.Clear();
        shown = null;
        (lp, core) = PyPrime.BestCore();
        run = new RunRecord
        {
            Test = RunRecord.PyPrime, Time = DateTime.Now, Mode = m.Name, Size = m.Size, Core = core,
            Library = "PYPrime 2.2", Note = NoteBox.Text.Trim(),
        };

        RunButton.Content = "Stoppen";
        RunButton.Style = (Style)Application.Current.Resources["DefaultButtonStyle"];
        ModeBar.IsEnabled = ClearButton.IsEnabled = false;
        CopyButton.Visibility = Visibility.Collapsed;
        ScoreText.Text = "--";
        AutomationProperties.SetName(ScoreBlock, "Durchschnittszeit wird gemessen");
        Progress.Value = 0;
        Progress.Opacity = 1;
        PhaseText.Text = "Wird vorbereitet";
        RunChart.Reset();
        foreach (var c in Checks) c.Set(State.Idle, "Wartet");
        CoreCheck.Set(State.Running, $"Kern {core}", "Läuft mit Priorität „Hoch“");
        CoreText.Text = $"PYPrime 2.2 · Kern {core} – Ausführung";
        SetVerdict(State.Running, "Test läuft", "Bitte warten. Klicken Sie zum Abbrechen auf „Stoppen“.");

        quiet.Restart();
        hangTimer.Start();
    }

    void OnEvent(PrimeEvent e)
    {
        quiet.Restart();
        if (stopRequested) return;
        switch (e.Kind)
        {
            case "step":
                if (!started || e.Step == 1) Stage($"PYPrime – Durchlauf {e.Run}");
                started = true;
                PhaseText.Text = mode.Runs > 1 ? $"{e.Run} / {mode.Runs} – Durchlauf wird berechnet" : "Berechnung läuft";
                Progress.Value = Math.Min(1, (e.Run - 1 + e.Step / 10.0) / mode.Runs);
                ValidCheck.Set(State.Running, "Wird geprüft");
                break;

            case "run":
                started = true;
                RunChart.Add(e.Run, e.Seconds);
                Progress.Value = (double)e.Run / mode.Runs;
                if (!e.Valid)
                {
                    invalidRun = e.Run;
                    RunChart.Headline = "INVALID";
                    RunChart.Note = $"Durchlauf {e.Run}";
                    break;
                }
                times.Add(e.Seconds);
                double score = PyPrime.Score(times);
                ScoreText.Text = score.ToString("0.000");
                RunChart.Headline = $"{e.Seconds:0.000} s";
                RunChart.Note = $"Durchlauf {e.Run}";
                break;
        }
    }

    /// <summary>A hung benchmark prints nothing. The limit leaves room for slow PCs and the silent last phase.</summary>
    void CheckHang()
    {
        if (!running || hung || stopRequested || error != null) return;
        double sizeB = PyPrime.SieveBytes(mode.Size) * 8 / 1e9;
        if (!started && quiet.Elapsed.TotalSeconds > StartLimit)
        {
            error = "start";
            pyprime.Kill();
        }
        else if (started && quiet.Elapsed.TotalSeconds > 60 + 12 * sizeB)
        {
            hung = true;
            pyprime.Kill();
        }
    }

    // ---------------------------------------------------------------- result

    void Cancelled()
    {
        PhaseText.Text = "Abgebrochen";
        foreach (var c in Checks)
            if (c.State is State.Running or State.Idle) c.Set(State.Idle, "Nicht ausgeführt");
        CoreCheck.Set(State.Idle, $"Kern {core}", "Von Windows ausgewählter schnellster Kern");
        SetVerdict(State.Idle, "Abgebrochen", "Dieser Durchlauf wurde nicht gespeichert.");
    }

    void Finish(int exit, HardwareErrors? whea)
    {
        CoreCheck.Set(State.Idle, $"Kern {core}", "Von Windows ausgewählter schnellster Kern");
        if (error != null)
        {
            PhaseText.Text = "Ausführung nicht möglich";
            foreach (var c in Checks) c.Set(State.Idle, "Nicht ausgeführt");
            SetVerdict(State.Warn, "PYPrime konnte nicht ausgeführt werden",
                "PYPrime konnte nicht gestartet werden oder reagiert nicht. Prüfen Sie, ob Ihre Sicherheitssoftware das Programm blockiert hat, und installieren Sie die Anwendung gegebenenfalls neu.");
            return;
        }

        bool completed = invalidRun > 0 || times.Count >= mode.Runs;
        bool crashed = !completed && (hung || Engine.IsComputeFault(exit));
        var problems = new List<string>();
        if (invalidRun > 0) problems.Add($"Falsches Ergebnis in Durchlauf {invalidRun} (INVALID).");
        if (hung) problems.Add("Die Berechnung wurde angehalten und reagiert nicht mehr.");
        else if (crashed) problems.Add($"PYPrime wurde unerwartet beendet (Code 0x{exit:X8}). Ursache können Rechenfehler von Arbeitsspeicher oder CPU sein.");
        if (whea?.Cpu > 0) problems.Add($"Windows hat {whea.Cpu} Speicher-/CPU-Hardwarefehler protokolliert.");

        if (whea == null) WheaCheck.Set(State.Idle, "Prüfung nicht möglich", "Das Ereignisprotokoll kann nicht gelesen werden");
        else if (whea.Cpu > 0) WheaCheck.Set(State.Fail, $"{whea.Cpu} Fehler", "Speicher-/CPU-Fehler");
        else if (whea.Pcie > 0) WheaCheck.Set(State.Warn, $"PCIe {whea.Pcie} Fehler", "Stammen häufig von Grafikkarte oder SSD und stehen möglicherweise nicht mit dem Speicher-OC in Verbindung.");
        else WheaCheck.Set(State.Pass, "Keine", "WHEA-Einträge während des Tests");

        if (!completed && problems.Count == 0)
        {
            PhaseText.Text = "Unterbrochen";
            foreach (var c in Checks)
                if (c.State is State.Running or State.Idle) c.Set(State.Idle, "Nicht ausgeführt");
            SetVerdict(State.Warn, "Der Test wurde unterbrochen",
                $"PYPrime wurde vorzeitig beendet (Code 0x{exit:X8}). Möglicherweise wurde es von der Sicherheitssoftware blockiert. Dieser Durchlauf wurde nicht gespeichert.");
            return;
        }

        if (invalidRun > 0) ValidCheck.Set(State.Fail, "INVALID", $"Falsches Ergebnis in Durchlauf {invalidRun}");
        else if (completed) ValidCheck.Set(State.Pass, "Alle Ergebnisse VALID", $"{times.Count} Durchläufe mit korrektem Ergebnis");
        else ValidCheck.Set(State.Fail, "Unterbrochen", "Keine Prüfung möglich, da der Lauf vorzeitig beendet wurde");

        double spread = 0;
        if (invalidRun > 0) SpreadCheck.Set(State.Idle, "Nicht geprüft", "Kein Vergleich, da ein Ergebnis falsch war");
        else if (times.Count >= 2)
        {
            double mean = times.Average();
            spread = Math.Sqrt(times.Sum(t => (t - mean) * (t - mean)) / times.Count) / mean * 100;
            SpreadCheck.Set(spread <= SpreadLimit ? State.Pass : State.Warn, $"±{spread:0.0}%",
                spread <= SpreadLimit ? $"{times.Min():0.000}–{times.Max():0.000} s" : "Andere Anwendungen oder Temperaturen können die Messung beeinflussen.");
        }
        else SpreadCheck.Set(State.Idle, times.Count == 1 ? "Nur ein Durchlauf" : "Nicht geprüft", times.Count == 1 ? "Bei nur einem Durchlauf ist kein Vergleich möglich" : null);

        run.RunTimes = [.. times];
        run.Seconds = invalidRun > 0 ? 0 : PyPrime.Score(times);
        ScoreText.Text = run.Seconds > 0 ? run.Seconds.ToString("0.000") : "--";
        AutomationProperties.SetName(ScoreBlock, run.Seconds > 0 ? $"Durchschnittszeit {run.Seconds:0.000} s" : "Keine Durchschnittszeit");
        PhaseText.Text = crashed ? "Unerwartet beendet" : "Abgeschlossen";

        if (problems.Count > 0)
        {
            run.Verdict = State.Fail;
            run.Summary = string.Join(" ", problems);
            SetVerdict(State.Fail, "Instabil: Fehler erkannt", run.Summary + " Lockern Sie die Speicher-OC-Einstellungen.");
        }
        else if (spread > SpreadLimit)
        {
            run.Verdict = State.Warn;
            run.Summary = $"Große Laufzeitschwankung (±{spread:0.0} %).";
            SetVerdict(State.Warn, "Prüfung erforderlich: Laufzeiten schwanken",
                "Alle Ergebnisse sind korrekt, aber die Laufzeiten sind nicht stabil. Schließen Sie andere Anwendungen und wiederholen Sie den Test.");
        }
        else
        {
            run.Verdict = State.Pass;
            run.Summary = $"Keine Fehler, {run.Seconds:0.000} s";
            double best = history.BestPrime(run.Size);
            string delta = best <= 0 ? ""
                : run.Seconds < best ? $"Persönlichen Bestwert um {best - run.Seconds:0.000} s verbessert."
                : $"Abweichung zum persönlichen Bestwert: {(run.Seconds / best - 1) * 100:+0.0;-0.0} %.";
            SetVerdict(State.Pass, $"Keine Fehler gefunden ({run.Seconds:0.000} s)",
                delta + "PYPrime ist ein Kurzbenchmark. Prüfen Sie die Speicherstabilität zusätzlich mit einem längeren Test.");
        }
        if (record)
        {
            history.Add(run);
            shown = run;
        }
    }

    void SetVerdict(State state, string title, string detail)
    {
        VerdictTitle.Text = title;
        VerdictDetail.Text = detail;
        Ring.IsActive = state == State.Running;
        VerdictDisc.Fill = state == State.Idle ? Theme.Get("ControlStrongFillColorDisabledBrush") : Theme.Brush(state);
        VerdictDisc.Visibility = state == State.Running ? Visibility.Collapsed : Visibility.Visible;
        CheckMark.Visibility = state == State.Pass ? Visibility.Visible : Visibility.Collapsed;
        CrossMark.Visibility = state == State.Fail ? Visibility.Visible : Visibility.Collapsed;
        WarnMark.Visibility = state == State.Warn ? Visibility.Visible : Visibility.Collapsed;
        FrameworkElementAutomationPeer.FromElement(VerdictTitle)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
