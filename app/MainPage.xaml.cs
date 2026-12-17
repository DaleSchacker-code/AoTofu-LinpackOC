using System.Diagnostics;
using LinpackOC.Controls;
using LinpackOC.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace LinpackOC;

public sealed partial class MainPage : Page
{
    sealed record Mode(string Name, int N);

    static readonly Mode[] Modes = [new("Schnell", 10000), new("Standard", 20000), new("Hohe Last", 30000)];
    const int CoreN = 4000;
    const double ResidualLimit = 16;          // HPL pass threshold
    const ulong MemoryMargin = 1UL << 30;     // the engine keeps 1 GB free for Windows
    const double SecondsPerCore = 0.5;        // per-core check on a typical desktop CPU

    sealed record CoreResult(bool Ok, string Hash, double Gflops);

    readonly Engine engine = new();
    readonly History history = AppState.History;
    readonly Settings settings = AppState.Settings;
    readonly List<CoreTile> tiles = [];
    readonly Stopwatch clock = new();
    readonly DispatcherTimer sensorTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly string cpuName = SystemInfo.CpuName;

    Telemetry? telemetry;
    bool running, stopRequested, reading, engineMissing;
    string layoutKey = "";

    // ---- state of the current run
    RunRecord run = new();
    string phase = "";
    string? error;
    bool residualOk, finished, record, hung;
    readonly Stopwatch quiet = new();   // time since the engine last said anything
    int activeCore = -1;
    int[] lps = [];
    CoreResult?[] cores = [];
    readonly List<double> luMhz = [];
    RunRecord? shown;   // the result the copy button copies

    public MainPage()
    {
        InitializeComponent();
        CpuText.Text = cpuName;
        VersionText.Text = $"Linpack OC {SystemInfo.AppVersion}";
        ModeBar.SelectedItem = ModeBar.Items[Math.Clamp(settings.Mode, 0, Modes.Length - 1)];
        MakeTiles(Math.Max(1, Environment.ProcessorCount / 2));
        SetVerdict(State.Idle, VerdictTitle.Text, VerdictDetail.Text);
        sensorTimer.Tick += async (_, _) => await ReadSensorsAsync();
        SizeChanged += (_, e) => ApplyLayout(e.NewSize.Width);
        ShowMode();
        Loaded += (_, _) =>
        {
            RunButton.Focus(FocusState.Programmatic);
            if (!File.Exists(Engine.ExePath))
            {
                engineMissing = true;
                RunButton.IsEnabled = false;
                ShowNotice(InfoBarSeverity.Error, "Berechnungsprogramm nicht gefunden",
                    "linpack-engine.exe fehlt. Prüfen Sie, ob Ihre Sicherheitssoftware die Datei unter Quarantäne gestellt hat, und installieren Sie die Anwendung gegebenenfalls neu.");
            }
            else if (history.Problem is { } problem) ShowNotice(InfoBarSeverity.Warning, "Verlauf", problem);
            if (Args.Contains("--run") && !Args.Contains("--prime")) _ = RunAsync();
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
        engine.Kill();
        History.ClearRunning();
    }

    void ShowNotice(InfoBarSeverity severity, string title, string message)
    {
        NoticeBar.Severity = severity;
        NoticeBar.Title = title;
        NoticeBar.Message = message;
        NoticeBar.IsOpen = true;
    }

    public void ShowCrash(RunRecord crash)
    {
        PhaseText.Text = "Der PC ist beim letzten Test abgestürzt";
        shown = crash;
        SetVerdict(State.Fail, "Instabil: Der PC ist während des letzten Tests abgestürzt",
            $"Der PC ist beim Testmodus {crash.Mode} am {crash.Time:dd.MM HH:mm} abgestürzt: {crash.Summary} Lockern Sie die OC-Einstellungen. (Dies gilt auch bei einem manuell ausgelösten Reset.)");
        ShowMode();
    }

    /// <summary>Remembers on disk what is being computed, in case the PC goes down.</summary>
    void Stage(string text)
    {
        if (record) History.MarkRunning(run, text);
    }

    // ---------------------------------------------------------------- layout

    /// <summary>Two columns on a wide window, one column on a narrow one.</summary>
    void ApplyLayout(double width)
    {
        double content = Math.Min(width, Root.MaxWidth) - Root.Padding.Left - Root.Padding.Right;
        bool wide = content >= 1000;
        double right = wide ? content - LeftColumn.Width.Value - 16 : content;
        int checkCols = right >= 700 ? 4 : 2, chartCols = right >= 620 ? 3 : 1, historyCols = content >= 900 ? 2 : 1;
        int maxCoreCols = Math.Clamp((int)((right - 40) / 150), 2, 8);
        int coreRows = (tiles.Count + maxCoreCols - 1) / maxCoreCols, coreCols = (tiles.Count + coreRows - 1) / coreRows;

        string key = $"{wide}{checkCols}{chartCols}{historyCols}{coreCols}{tiles.Count}";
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

        Arrange(CheckGrid, [ResidualCheck, CoreCheck, RepeatCheck, WheaCheck], checkCols);
        Arrange(ChartGrid, [GflopsCard, ClockCard, PowerCard], chartCols);
        Arrange(HistoryGrid, [HistoryChart, HistoryTable], historyCols);
        Arrange(CoreGrid, [.. tiles], coreCols);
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

    void MakeTiles(int count)
    {
        if (tiles.Count == count) return;
        tiles.Clear();
        CoreGrid.Children.Clear();
        for (int i = 0; i < count; i++)
        {
            var tile = new CoreTile(i);
            CoreGrid.Children.Add(tile);
            tiles.Add(tile);
        }
        layoutKey = "";
        ApplyLayout(ActualWidth > 0 ? ActualWidth : 1280);
    }

    // ---------------------------------------------------------------- controls

    async void RunButton_Click(object sender, RoutedEventArgs e)
    {
        if (running) Stop();
        else await RunAsync();
    }

    void ModeBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (settings.Mode != ModeBar.Items.IndexOf(ModeBar.SelectedItem) && ModeBar.SelectedItem != null)
        {
            settings.Mode = ModeBar.Items.IndexOf(ModeBar.SelectedItem);
            settings.Save();
        }
        ShowMode();
    }

    async void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = Dialog("Möchten Sie den LINPACK-Verlauf löschen?", "Der Leistungsverlauf und die Referenzwerte für die Reproduzierbarkeitsprüfung werden gelöscht. Der PYPrime-Verlauf bleibt erhalten.", "Löschen", "Abbrechen");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        history.Clear(RunRecord.Linpack);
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
        var dialog = Dialog("Möchten Sie diesen Eintrag löschen?", $"{r.Mode}-Test vom {r.TimeText} ({r.VerdictText}, {r.GflopsText} GFLOPS)", "Löschen", "Abbrechen");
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
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Margin = new Thickness(0, 0, 20, 0), Text = string.Join("\n\n",
            "Mit „Test starten“ wird LINPACK einmal auf allen Kernen ausgeführt. Anschließend wird dieselbe kleinere Aufgabe einzeln auf jedem Kern berechnet. Es gibt keine Wiederholungen; der Test dauert wenige Sekunden bis einige Dutzend Sekunden.",
            "Rechengenauigkeit: Das Ergebnis wird in die ursprüngliche Gleichung eingesetzt und der Fehler gemessen. Ein Wert über dem Grenzwert (16) weist auf einen Rechenfehler hin.",
            "Kernübereinstimmung: Die Ergebnisse werden einzeln pro Kern bei maximalem Takt verglichen. Abweichende Ergebnisse weisen auf instabile Einstellungen dieses Kerns hin (z. B. Curve Optimizer).",
            "Reproduzierbarkeit: Eine stabile CPU liefert bei derselben Berechnung immer dasselbe Ergebnis. Der erste Lauf wird als Referenz gespeichert; ab dem zweiten Lauf erfolgt ein bitgenauer Vergleich.",
            "Hardwarefehler: Zählt die während des Tests von Windows protokollierten CPU- und Speicherfehler. PCIe-Fehler werden nur als Hinweis angezeigt, da sie häufig von Grafikkarten oder SSDs verursacht werden.",
            "Bei einem PC-Absturz zeigt und speichert die Anwendung beim nächsten Start, während welcher Berechnung der Absturz auftrat.",
            "Hinweis: Dies ist ein kurzer Schnelltest. Auch ein bestandenes Ergebnis garantiert keine Langzeitstabilität. Da keine Temperaturen angezeigt werden, sollten Sie bei Zweifeln ein separates Überwachungstool verwenden.") };
        var dialog = Dialog("Erläuterung der Bewertung", null, null, "Schließen");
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
        ulong need = (ulong)m.N * (ulong)m.N * 8;
        var parts = new List<string>();
        if (Estimate(m.N) is { } sec) parts.Add($"ca. {sec:0}s");
        parts.Add($"N={m.N:#,0}");
        parts.Add($"Speicher {need / 1e9:0.0} GB");
        if (need + MemoryMargin > SystemInfo.AvailableMemory) parts.Add("Nicht genügend freier Arbeitsspeicher");
        ModeText.Text = string.Join(" · ", parts);
        if (!running) Gauge.SetScale(history.Best(m.N));
        HistoryNote.Text = $"{m.Name} · N={m.N:#,0} · GFLOPS (× = instabil)";
        HistoryChart.Show(history.Runs.Where(r => r.IsLinpack && r.N == m.N));
        HistoryList.ItemsSource = history.Runs.Where(r => r.IsLinpack).Reverse().ToList();
        ClearButton.IsEnabled = history.Runs.Any(r => r.IsLinpack) && !running;
        CopyButton.Visibility = shown != null && !running ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Expected test length from this PC's earlier runs; null before the first run.</summary>
    double? Estimate(int n)
    {
        double overhead = 1 + SecondsPerCore * tiles.Count;
        if (history.LastPass(n) is { } same) return same.Seconds + overhead;
        var any = history.Runs.LastOrDefault(r => r.IsLinpack && r.Verdict == State.Pass && r.Gflops > 0);
        return any == null ? null : 2.0 / 3.0 * Math.Pow(n, 3) / (any.Gflops * 1e9) + overhead;
    }

    CheckTile[] Checks => [ResidualCheck, CoreCheck, RepeatCheck, WheaCheck];

    // ---------------------------------------------------------------- run

    async Task<bool> ConfirmAsync(Mode mode)
    {
        if (!settings.CautionAccepted)
        {
            var dialog = Dialog("Vor dem Test", string.Join("\n\n",
                "Dieser Test belastet CPU und Arbeitsspeicher maximal. Bei instabilen OC-Einstellungen kann der PC einfrieren oder unerwartet neu starten.",
                "Speichern Sie alle geöffneten Dateien, bevor Sie den Test starten.",
                "Diese Anwendung zeigt keine Temperaturen an. Wenn Sie Zweifel an der Kühlung haben, überwachen Sie die Temperaturen während des Tests mit einem separaten Tool."),
                "Verstanden – starten", "Abbrechen");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
            settings.CautionAccepted = true;
            settings.Save();
        }
        ulong need = (ulong)mode.N * (ulong)mode.N * 8 + MemoryMargin, free = SystemInfo.AvailableMemory;
        if (need > free)
        {
            await Dialog("Nicht genügend freier Arbeitsspeicher",
                $"{mode.Name}Der Modus benötigt etwa {need / 1e9:0.0} GB freien Arbeitsspeicher; verfügbar sind derzeit {free / 1e9:0.0} GB. Schließen Sie andere Anwendungen oder wählen Sie einen kleineren Testmodus.",
                null, "Schließen").ShowAsync();
            return false;
        }
        return true;
    }

    async Task RunAsync()
    {
        if (running || engineMissing) return;
        var mode = Selected;
        // test hooks: simulate a failure, or a load small enough not to stress the PC; neither is recorded
        string? fault = Args.SkipWhile(a => a != "--fault").Skip(1).FirstOrDefault();
        bool light = Args.Contains("--light");
        if (light) mode = mode with { N = 4000 };
        else if (!await ConfirmAsync(mode)) return;
        if (running) return;
        running = true;
        RunningChanged?.Invoke();
        record = fault == null && !light;
        NoticeBar.IsOpen = false;
        Begin(mode);

        int exit;
        try { exit = await engine.RunAsync(run.N, light ? 1000 : CoreN, fault, OnEvent); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { exit = -1; error ??= "start"; }

        History.ClearRunning();   // still alive
        sensorTimer.Stop();
        clock.Stop();
        while (reading) await Task.Delay(20);   // the sensor read still uses the query
        telemetry?.Dispose();
        telemetry = null;
        if (stopRequested) Cancelled();
        else
        {
            PhaseText.Text = "Hardwarefehler werden geprüft";
            await Task.Delay(1500);   // corrected machine-check errors reach the log with a delay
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

    void Begin(Mode mode)
    {
        stopRequested = finished = residualOk = hung = false;
        error = null;
        phase = "";
        activeCore = -1;
        cores = new CoreResult?[tiles.Count];
        lps = [];
        luMhz.Clear();
        shown = null;
        run = new RunRecord { Time = DateTime.Now, Mode = mode.Name, N = mode.N, Note = NoteBox.Text.Trim() };

        RunButton.Content = "Stoppen";
        RunButton.Style = (Style)Application.Current.Resources["DefaultButtonStyle"];
        ModeBar.IsEnabled = ClearButton.IsEnabled = false;
        CopyButton.Visibility = Visibility.Collapsed;
        Gauge.Clear();
        Progress.Value = 0;
        Progress.Opacity = 1;
        PhaseText.Text = "Wird vorbereitet";
        foreach (var c in (LineChart[])[GflopsChart, ClockChart, PowerChart]) c.Reset();
        foreach (var t in tiles) t.Reset();
        CoreNote.Text = "";
        foreach (var c in Checks) c.Set(State.Idle, "Wartet");
        SetVerdict(State.Running, "Test läuft", "Bitte warten. Klicken Sie zum Abbrechen auf „Stoppen“.");

        telemetry = new Telemetry();
        clock.Restart();
        quiet.Restart();
        sensorTimer.Start();
    }

    void OnEvent(EngineEvent e)
    {
        quiet.Restart();
        if (stopRequested) return;
        switch (e.Kind)
        {
            case "info":
                run.Library = $"{e.Library} {e.Kernel}";
                run.Threads = e.LogicalProcessors.Length;
                run.Format = e.Format;
                if (e.Groups > 1)
                    ShowNotice(InfoBarSeverity.Informational, "Es werden nur einige Kerne getestet",
                        "Dieser PC verfügt über mehr als 64 logische Prozessoren. Daher werden nur die Kerne einer Windows-Prozessgruppe getestet.");
                LibText.Text = $"{e.Library} ({e.Kernel}) · {run.Threads} Threads";
                lps = e.LogicalProcessors;
                MakeTiles(lps.Length);
                cores = new CoreResult?[lps.Length];
                break;

            case "phase":
                phase = e.Phase;
                switch (phase)
                {
                    case "gen":
                        PhaseText.Text = "Matrix wird vorbereitet";
                        Stage("LINPACK-Berechnung auf allen Kernen");
                        break;
                    case "lu":
                        PhaseText.Text = "LINPACK wird berechnet";
                        Progress.Value = 0.03;
                        foreach (var t in tiles) t.Set(State.Running, "Berechnung läuft");
                        break;
                    case "verify":
                        PhaseText.Text = "Ergebnis wird überprüft";
                        Stage("Ergebnisprüfung");
                        Progress.Value = 0.6;
                        ResidualCheck.Set(State.Running, "Wird geprüft");
                        foreach (var t in tiles) t.Set(State.Idle, "Wartet");
                        break;
                    case "cores":
                        Progress.Value = 0.64;
                        CoreCheck.Set(State.Running, "Wird geprüft");
                        double now = clock.Elapsed.TotalSeconds;
                        ClockChart.SetMark(now, "Pro Kern");
                        PowerChart.SetMark(now, "Pro Kern");
                        break;
                }
                break;

            case "prog":
                Progress.Value = 0.03 + 0.57 * Math.Clamp(e.Fraction, 0, 1);
                PhaseText.Text = $"LINPACK wird berechnet {e.Fraction:P0}";
                GflopsChart.Add(e.Time, e.Gflops);
                GflopsChart.Headline = $"{e.Gflops:0} GFLOPS";
                Gauge.Set(e.Gflops);
                break;

            case "lu":
                run.Gflops = e.Gflops;
                run.Seconds = e.Seconds;
                Gauge.Set(e.Gflops, 700);
                GflopsChart.Headline = $"{e.Gflops:0.0} GFLOPS";
                GflopsChart.Note = $"{e.Seconds:0.00} s";
                break;

            case "verify":
                run.Residual = e.Residual;
                run.Hash = e.Hash;
                residualOk = e.Info == 0 && double.IsFinite(e.Residual) && e.Residual < ResidualLimit;
                ResidualCheck.Set(residualOk ? State.Pass : State.Fail, residualOk ? "Bestanden" : "Nicht bestanden",
                    double.IsFinite(e.Residual) && e.Residual < 1e90 ? $"Residuum {Residual(e.Residual)} (Grenzwert: unter 16)" : "Das Ergebnis ist keine gültige Zahl");
                var rep = residualOk ? history.CheckRepeatable(run) : (State.Fail, "Vergleich nicht möglich", "Das Berechnungsergebnis ist fehlerhaft");
                RepeatCheck.Set(rep.Item1, rep.Item2, rep.Item3);
                break;

            case "core0" when e.Core >= 0 && e.Core < tiles.Count:
                activeCore = e.Core;
                tiles[e.Core].PeakMhz = 0;
                tiles[e.Core].Set(State.Running, "Berechnung läuft");
                PhaseText.Text = $"Kernprüfung {e.Core + 1} / {tiles.Count}";
                CoreNote.Text = "Berechnung einzeln pro Kern mit maximalem Takt";
                Stage($"Berechnung auf Kern {e.Core}");
                break;

            case "core" when e.Core >= 0 && e.Core < cores.Length:
                cores[e.Core] = new CoreResult(e.Info == 0 && double.IsFinite(e.Residual) && e.Residual < ResidualLimit, e.Hash, e.Gflops);
                tiles[e.Core].Set(State.Idle, "Wartet auf Vergleich");
                tiles[e.Core].SetDetail($"{e.Gflops:0.0} GFLOPS");
                activeCore = -1;
                Progress.Value = 0.64 + 0.36 * (e.Core + 1) / tiles.Count;
                break;

            case "done":
                finished = true;
                break;

            case "error":
                error = e.Message;
                break;
        }
    }

    static string Residual(double r) => r < 100 ? r.ToString("0.0000") : r.ToString("0.0E+0");

    /// <summary>
    /// An unstable CPU sometimes hangs instead of crashing. The engine reports at least once per
    /// column block, so a long silence means it is stuck. The limit is generous for slow PCs.
    /// </summary>
    void CheckHang()
    {
        if (!running || hung || stopRequested || !quiet.IsRunning) return;
        double gflops = history.Runs.Where(r => r.Gflops > 0).Select(r => r.Gflops).DefaultIfEmpty(20).Min();
        double limit = 60 + 2 * 2.0 / 3.0 * Math.Pow(run.N, 3) / (gflops * 1e9);
        if (quiet.Elapsed.TotalSeconds < limit) return;
        hung = true;
        engine.Kill();
    }

    async Task ReadSensorsAsync()
    {
        CheckHang();
        if (reading || telemetry is not { } source) return;
        reading = true;
        Sample? s;
        try { s = await Task.Run(source.Read); }
        finally { reading = false; }
        if (s == null || !sensorTimer.IsEnabled) return;

        double t = clock.Elapsed.TotalSeconds;
        var mhz = lps.Select(lp => s.Mhz.GetValueOrDefault(lp)).ToArray();
        bool hasClock = mhz.Length > 0 && mhz.All(v => v > 0);
        if (phase == "lu" && hasClock)
        {
            luMhz.Add(mhz.Average());
            for (int i = 0; i < mhz.Length && i < tiles.Count; i++)
            {
                tiles[i].SetClock(mhz[i]);
                if (s.CoreWatts.TryGetValue(lps[i], out double w)) tiles[i].SetDetail($"{w:0.0} W");
            }
        }
        else if (phase == "cores" && activeCore >= 0 && activeCore < mhz.Length && mhz[activeCore] > 0)
        {
            var tile = tiles[activeCore];
            tile.PeakMhz = Math.Max(tile.PeakMhz, mhz[activeCore]);
            tile.SetClock(tile.PeakMhz);
        }

        // all-core average while every core is loaded, the busy core alone afterwards
        double ghz = phase switch
        {
            "lu" when hasClock => mhz.Average() / 1000,
            "cores" when activeCore >= 0 && activeCore < mhz.Length => mhz[activeCore] / 1000,
            _ => 0,
        };
        if (ghz > 0)
        {
            ClockChart.Add(t, ghz);
            ClockChart.Headline = $"{ghz:0.00} GHz";
        }
        if (s.PackageWatts is { } pkg && pkg > 0)
        {
            PowerChart.Add(t, pkg);
            PowerChart.Headline = $"{pkg:0} W";
        }
    }

    // ---------------------------------------------------------------- result

    void Cancelled()
    {
        PhaseText.Text = "Abgebrochen";
        foreach (var t in tiles) t.Set(State.Idle, "Wartet");
        foreach (var c in Checks)
            if (c.State is State.Running or State.Idle) c.Set(State.Idle, "Nicht ausgeführt");
        SetVerdict(State.Idle, "Abgebrochen", "Dieser Durchlauf wurde nicht gespeichert.");
    }

    void Finish(int exit, HardwareErrors? whea)
    {
        MarkMissingSensors();
        if (error != null)
        {
            PhaseText.Text = "Ausführung nicht möglich";
            foreach (var c in Checks) c.Set(State.Idle, "Nicht ausgeführt");
            foreach (var t in tiles) t.Set(State.Idle, "Wartet");
            SetVerdict(State.Warn, "Ausführung fehlgeschlagen", error switch
            {
                "memory" => "Nicht genügend freier Arbeitsspeicher. Schließen Sie andere Anwendungen oder wählen Sie einen kleineren Testmodus.",
                "dll" => "libopenblas.dll kann nicht geladen werden. Installieren Sie die Anwendung neu.",
                _ => "Das Berechnungsprogramm (linpack-engine.exe) kann nicht gestartet werden. Prüfen Sie, ob Ihre Sicherheitssoftware die Datei unter Quarantäne gestellt hat, und installieren Sie die Anwendung gegebenenfalls neu.",
            });
            return;
        }

        var problems = new List<string>();
        bool crashed = !finished;
        if (hung) problems.Add("Die Berechnung wurde angehalten und reagiert nicht mehr. Dieses Verhalten kann bei instabilen OC-Einstellungen auftreten.");
        if (crashed && Engine.IsComputeFault(exit))
            problems.Add($"Das Berechnungsprogramm wurde unerwartet beendet (Code 0x{exit:X8}). Ursache können Rechenfehler von CPU oder Arbeitsspeicher sein.");
        if (run.Residual != null && !residualOk) problems.Add("Das LINPACK-Ergebnis ist falsch.");
        problems.AddRange(CheckCores(crashed && (hung || Engine.IsComputeFault(exit))));
        if (residualOk && RepeatCheck.State == State.Fail) problems.Add("Das Ergebnis stimmt trotz identischer Berechnung nicht mit früheren Ergebnissen überein.");
        if (whea?.Cpu > 0) problems.Add($"Windows hat {whea.Cpu} CPU-/Speicher-Hardwarefehler protokolliert.");

        if (run.Residual == null) ResidualCheck.Set(crashed ? State.Fail : State.Idle, "Unterbrochen", "Keine Prüfung möglich, da der Lauf vorzeitig beendet wurde");
        if (run.Hash == "") RepeatCheck.Set(State.Idle, "Nicht geprüft");
        if (whea == null) WheaCheck.Set(State.Idle, "Prüfung nicht möglich", "Das Ereignisprotokoll kann nicht gelesen werden");
        else if (whea.Cpu > 0) WheaCheck.Set(State.Fail, $"{whea.Cpu} Fehler", "CPU-/Speicherfehler");
        else if (whea.Pcie > 0) WheaCheck.Set(State.Warn, $"PCIe {whea.Pcie} Fehler", "Stammen häufig von Grafikkarte oder SSD und stehen möglicherweise nicht mit dem CPU-OC in Verbindung.");
        else WheaCheck.Set(State.Pass, "Keine", "WHEA-Einträge während des Tests");

        run.PeakWatts = PowerChart.Points.Count > 0 ? PowerChart.Points.Max(p => p.Y) : null;
        run.AverageMhz = luMhz.Count > 0 ? luMhz.Average() : null;
        if (run.PeakWatts is { } w) (PowerChart.Headline, PowerChart.Note) = ($"{w:0} W", "Maximum");
        if (run.AverageMhz is { } m) (ClockChart.Headline, ClockChart.Note) = ($"{m / 1000:0.00} GHz", "Durchschnitt aller Kerne");

        if (!crashed && problems.Count == 0 && (run.Residual == null || cores.Any(c => c == null)))
        {
            PhaseText.Text = "Abgeschlossen";
            SetVerdict(State.Warn, "Ein Teil der Ergebnisse konnte nicht empfangen werden", "Da keine Bewertung möglich war, wurde dieser Durchlauf nicht gespeichert. Starten Sie den Test erneut.");
            return;
        }
        if (crashed && problems.Count == 0)
        {
            // stopped from outside (security software, task manager): not a sign of instability
            PhaseText.Text = "Unterbrochen";
            SetVerdict(State.Warn, "Der Test wurde unterbrochen",
                $"Das Berechnungsprogramm wurde vorzeitig beendet (Code 0x{exit:X8}). Möglicherweise wurde es von der Sicherheitssoftware blockiert. Dieser Durchlauf wurde nicht gespeichert.");
            return;
        }
        PhaseText.Text = crashed ? "Unerwartet beendet" : "Abgeschlossen";

        if (problems.Count > 0)
        {
            run.Verdict = State.Fail;
            run.Summary = string.Join(" ", problems);
            SetVerdict(State.Fail, "Instabil: Fehler erkannt", run.Summary + " Lockern Sie die OC-Einstellungen.");
        }
        else if (RepeatCheck.State == State.Warn)
        {
            run.Verdict = State.Warn;
            run.Summary = "Das Berechnungsergebnis stimmt nicht mit früheren Ergebnissen überein.";
            SetVerdict(State.Warn, "Prüfung erforderlich: Ergebnis weicht von früheren Läufen ab", "Bei einem der Durchläufe ist möglicherweise ein Rechenfehler aufgetreten. Führen Sie den Test erneut aus.");
        }
        else
        {
            run.Verdict = State.Pass;
            run.Summary = $"Keine Fehler, {run.Gflops:0.0} GFLOPS";
            double best = history.Best(run.N);
            string delta = best <= 0 ? ""
                : run.Gflops > best ? $"Persönlichen Bestwert um {run.Gflops - best:0.0} GFLOPS  verbessert."
                : $"Abweichung zum persönlichen Bestwert: {(run.Gflops / best - 1) * 100:+0.0;-0.0} %.";
            string pcie = whea?.Pcie > 0 ? "PCIe-Fehler wurden protokolliert, aber nicht in die Bewertung einbezogen, da sie häufig nicht mit der CPU zusammenhängen." : "";
            SetVerdict(State.Pass, "Keine Fehler gefunden", delta + pcie + "Dieser kurze Schnelltest garantiert keine Langzeitstabilität.");
        }
        if (record)
        {
            history.Add(run);
            shown = run;
        }
    }

    /// <summary>Some PCs do not expose clocks or power to Windows; say so instead of leaving "--".</summary>
    void MarkMissingSensors()
    {
        foreach (var chart in (LineChart[])[ClockChart, PowerChart])
            if (chart.Points.Count == 0) (chart.Headline, chart.Note) = ("--", "Auf diesem PC nicht verfügbar");
    }

    /// <summary>Every core solved the same problem, so the answer most cores agree on is the right one.</summary>
    List<string> CheckCores(bool computeFault)
    {
        var done = cores.OfType<CoreResult>().ToList();
        if (done.Count < cores.Length)
        {
            bool died = activeCore >= 0 && computeFault;
            for (int i = 0; i < cores.Length && i < tiles.Count; i++)
                tiles[i].Set(i == activeCore && died ? State.Fail : State.Idle, i == activeCore && died ? "Unerwartet beendet" : cores[i] != null ? "Abgeschlossen" : "Nicht geprüft");
            CoreCheck.Set(died ? State.Fail : State.Idle, died ? "Unterbrochen" : "Nicht geprüft");
            CoreNote.Text = "";
            if (!died) return [];
            run.BadCores.Add($"{activeCore}");
            return [$"Der Test wurde während der Berechnung auf Kern {activeCore} angehalten."];
        }

        var top = done.GroupBy(c => c.Hash).OrderByDescending(g => g.Count()).First();
        bool majority = top.Count() > done.Count / 2;
        for (int i = 0; i < cores.Length; i++)
        {
            bool ok = cores[i]!.Ok && majority && cores[i]!.Hash == top.Key;
            tiles[i].Set(ok ? State.Pass : State.Fail, ok ? "Übereinstimmung" : "Keine Übereinstimmung");
            if (!ok) run.BadCores.Add($"{i}");
        }
        int good = cores.Length - run.BadCores.Count;
        CoreNote.Text = "Berechnet einzeln pro Kern mit maximalem Takt und vergleicht die Ergebnisse";
        CoreCheck.Set(good == cores.Length ? State.Pass : State.Fail, $"{good} / {cores.Length} Kern",
            good == cores.Length ? "Alle Ergebnisse stimmen überein" : majority ? $"Kerne {string.Join(", ", run.BadCores)} weichen ab" : "Die Ergebnisse weichen voneinander ab");
        if (good == cores.Length) return [];
        return [majority ? $"Die Berechnungsergebnisse der Kerne {string.Join(", ", run.BadCores)} stimmen nicht mit den anderen Kernen überein." : "Die Berechnungsergebnisse der einzelnen Kerne stimmen nicht überein."];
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
        // screen readers announce the new verdict
        FrameworkElementAutomationPeer.FromElement(VerdictTitle)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
