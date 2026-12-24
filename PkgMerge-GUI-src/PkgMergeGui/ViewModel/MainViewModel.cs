#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Media;
using PkgMergeGui.Services;

namespace PkgMergeGui.ViewModel;

/// <summary>
/// ViewModel for the PKGZ Merge window. All UI state lives here; the window (AXAML) only binds.
/// Backend services (MergeJob, Preflight, PkgInspector, AppSettings) are called unchanged.
/// The raw validation tags ("OK", "Missing", ...) stay internal logic; Converters.cs turns them into plain words.
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    readonly AppSettings _settings;
    readonly DispatcherTimer _debounceTimer;
    readonly DispatcherTimer _tickTimer;
    CancellationTokenSource? _validateCts;

    string _basePath = "", _updatePath = "", _outputDir = "";
    bool _isPkgz;

    PkgInfo? _baseInfo, _updateInfo;
    string _baseTagText = "—", _updateTagText = "—", _outputTagText = "—";
    bool _inputsSameFile;

    bool _preflightRunning;
    string _messageKind = "info", _messageTitle = "", _messageText = "";

    string _phaseText = "Not started", _percentText = "", _speedText = "";
    double _progressValue;
    bool _mergeRunning, _mergeDone, _mergeFailed, _confirmingStop;
    string _logText = "";
    bool _logExpanded, _settingsExpanded;
    string _copyLabel = "Copy log";

    bool _isDark;

    IBrush _progressFillA = new SolidColorBrush(Color.Parse("#1E3A6E"));
    IBrush _progressFillB = new SolidColorBrush(Color.Parse("#4C6FB3"));

    string _statusStrip = "Choose your files to begin";
    string _startHint = "";
    bool _startEnabled, _stopEnabled, _openEnabled, _checkEnabled = true;

    public MainViewModel() : this(AppSettings.Load()) { }

    public MainViewModel(AppSettings settings)
    {
        _settings = settings;
        _basePath = _settings.LastBasePath ?? "";
        _updatePath = _settings.LastUpdatePath ?? "";
        _outputDir = _settings.LastOutputDir ?? "";

        // Wait until typing pauses before touching the disk.
        _debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _debounceTimer.Tick += (_, _) => RunLightweightValidation();

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _tickTimer.Tick += Tick;
        _tickTimer.Start();

        _isDark = string.Equals(_settings.Theme, "dark", StringComparison.OrdinalIgnoreCase);   // light unless the user chose dark
        ApplyTheme(_isDark);

        UpdateProgressBarColors();

        ToggleThemeCommand = new RelayCommand(() => { _isDark = !_isDark; ApplyTheme(_isDark); _settings.Theme = _isDark ? "dark" : "light"; _settings.Save(); });

        BrowseBaseCommand = new RelayCommand(async () => await BrowseBase());
        BrowseUpdateCommand = new RelayCommand(async () => await BrowseUpdate());
        BrowseOutputCommand = new RelayCommand(async () => await BrowseOutput());
        StartMergeCommand = new RelayCommand(StartMerge, () => _startEnabled && !_mergeRunning);
        StopCommand = new RelayCommand(AskToStop, () => _mergeRunning);
        ConfirmStopCommand = new RelayCommand(ConfirmStop);
        KeepGoingCommand = new RelayCommand(() => ConfirmingStop = false);
        CheckFilesCommand = new RelayCommand(CheckFiles, () => !_preflightRunning && !_mergeRunning);
        OpenFolderCommand = new RelayCommand(OpenOutputFolder, () => _openEnabled);
        ToggleLogCommand = new RelayCommand(() => LogExpanded = !LogExpanded);
        CopyLogCommand = new RelayCommand(CopyLog);
        ToggleSettingsCommand = new RelayCommand(() => SettingsExpanded = !SettingsExpanded);

        RestartDebounce();
        UpdateStartEnabled();
        UpdateOpenEnabled();
        UpdateStatusStrip();
    }

    // ==================== Paths ====================

    public string BasePath
    {
        get => _basePath;
        set { if (Set(ref _basePath, value)) { _settings.LastBasePath = Clean(value); _settings.Save(); PathsChanged(); } }
    }

    public string UpdatePath
    {
        get => _updatePath;
        set { if (Set(ref _updatePath, value)) { _settings.LastUpdatePath = Clean(value); _settings.Save(); PathsChanged(); } }
    }

    public string OutputDir
    {
        get => _outputDir;
        set { if (Set(ref _outputDir, value)) { _settings.LastOutputDir = Clean(value); _settings.Save(); PathsChanged(); UpdateOpenEnabled(); } }
    }

    public bool IsPkgz
    {
        get => _isPkgz;
        set { if (Set(ref _isPkgz, value)) { RaisePropertyChanged(nameof(IsPlainPkg)); PathsChanged(); } }
    }

    /// <summary>Two-way partner of <see cref="IsPkgz"/> so both radio buttons bind without a converter.</summary>
    public bool IsPlainPkg
    {
        get => !_isPkgz;
        set { if (value) IsPkgz = false; }
    }

    /// <summary>Pasted paths often arrive wrapped in quotes ("Copy as path" in Explorer) or with stray spaces.</summary>
    static string Clean(string? p) => (p ?? "").Trim().Trim('"').Trim();

    void PathsChanged()
    {
        RestartDebounce();
        UpdateStartEnabled();
    }

    // ==================== Per-field status ====================

    public string BaseTagText { get => _baseTagText; private set => Set(ref _baseTagText, value); }
    public string UpdateTagText { get => _updateTagText; private set => Set(ref _updateTagText, value); }
    public string OutputTagText { get => _outputTagText; private set => Set(ref _outputTagText, value); }
    public bool InputsSameFile { get => _inputsSameFile; private set => Set(ref _inputsSameFile, value); }
    public PkgInfo? BaseInfo => _baseInfo;
    public PkgInfo? UpdateInfo => _updateInfo;

    // ==================== Message box ====================

    public string MessageKind { get => _messageKind; private set => Set(ref _messageKind, value); }
    public string MessageTitle { get => _messageTitle; private set => Set(ref _messageTitle, value); }
    public string MessageText
    {
        get => _messageText;
        private set { if (Set(ref _messageText, value)) { RaisePropertyChanged(nameof(HasMessage)); RaisePropertyChanged(nameof(PreflightText)); } }
    }
    public bool HasMessage => !string.IsNullOrEmpty(_messageText);
    /// <summary>Kept for compatibility with older bindings.</summary>
    public string PreflightText => _messageText;

    void Say(string kind, string title, string text)
    {
        MessageKind = kind;
        MessageTitle = title;
        MessageText = text;
    }

    void ClearMessage() => Say("info", "", "");

    // ==================== Progress ====================

    public bool PreflightRunning { get => _preflightRunning; private set => Set(ref _preflightRunning, value); }
    public bool CheckEnabled { get => _checkEnabled; private set => Set(ref _checkEnabled, value); }
    public string PhaseText { get => _phaseText; private set => Set(ref _phaseText, value); }
    public string PercentText { get => _percentText; private set => Set(ref _percentText, value); }
    public string SpeedText { get => _speedText; private set => Set(ref _speedText, value); }
    public double ProgressValue { get => _progressValue; private set => Set(ref _progressValue, value); }

    public bool MergeRunning
    {
        get => _mergeRunning;
        private set { if (Set(ref _mergeRunning, value)) { RaisePropertyChanged(nameof(ShowStopButton)); RaisePropertyChanged(nameof(ProgressActive)); } }
    }

    public bool MergeDone
    {
        get => _mergeDone;
        private set { if (Set(ref _mergeDone, value)) RaisePropertyChanged(nameof(StartLabel)); }
    }

    public bool MergeFailed { get => _mergeFailed; private set => Set(ref _mergeFailed, value); }

    public bool ConfirmingStop
    {
        get => _confirmingStop;
        private set { if (Set(ref _confirmingStop, value)) RaisePropertyChanged(nameof(ShowStopButton)); }
    }

    /// <summary>Stop is only offered while merging, and swaps for a Yes/No question once pressed.</summary>
    public bool ShowStopButton => _mergeRunning && !_confirmingStop;
    public string StartLabel => _mergeDone ? "Merge again" : "Start merge";

    public string LogText { get => _logText; private set => Set(ref _logText, value); }

    public bool LogExpanded
    {
        get => _logExpanded;
        set { if (Set(ref _logExpanded, value)) { RaisePropertyChanged(nameof(LogSummary)); RaisePropertyChanged(nameof(LogToggleLabel)); } }
    }

    public bool SettingsExpanded { get => _settingsExpanded; set => Set(ref _settingsExpanded, value); }
    public string CopyLabel { get => _copyLabel; private set => Set(ref _copyLabel, value); }

    public string LogSummary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(LogText)) return "Nothing logged yet.";
            var lines = LogText.Split('\n');
            var last = lines[^1].Trim();
            return last.Length > 90 ? last[..90] + "…" : last;
        }
    }

    public string ErrorCause => MergeFailed && MergeJob.Instance.ErrorMessage != null ? MergeJob.Instance.ErrorMessage : "";
    public string OutputFilename { get { var p = MergeJob.Instance.OutputPath; return p == null ? "" : Path.GetFileName(p); } }
    public string OutputSize { get { var b = MergeJob.Instance.OutputBytes; return b <= 0 ? "" : FormatBytes(b); } }
    public string VersionText => "Version " + Program.Version;

    public bool IsDark => _isDark;
    public string ThemeLabel => _isDark ? "Light mode" : "Dark mode";

    void ApplyTheme(bool dark)
    {
        Palette.IsDark = dark;
        if (Application.Current != null)
            Application.Current.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        RaisePropertyChanged(nameof(IsDark));
        RaisePropertyChanged(nameof(ThemeLabel));
        // Re-run the colour converters, which cannot see theme changes on their own.
        RaisePropertyChanged(nameof(BaseTagText));
        RaisePropertyChanged(nameof(UpdateTagText));
        RaisePropertyChanged(nameof(OutputTagText));
        RaisePropertyChanged(nameof(MessageKind));
    }

    public IBrush ProgressFillA => _progressFillA;
    public IBrush ProgressFillB => _progressFillB;

    void UpdateProgressBarColors()
    {
        // While actively merging, always blue — even if a previous merge was cancelled.
        bool cancelled = _mergeRunning ? false : MergeJob.Instance.Cancelled;
        if (cancelled || _mergeFailed)
        {
            _progressFillA = new SolidColorBrush(Color.Parse("#A3231B"));
            _progressFillB = new SolidColorBrush(Color.Parse("#C62B20"));
        }
        else if (_mergeDone)
        {
            _progressFillA = new SolidColorBrush(Color.Parse("#176030"));
            _progressFillB = new SolidColorBrush(Color.Parse("#7BD99A"));
        }
        else
        {
            _progressFillA = new SolidColorBrush(Color.Parse("#1E3A6E"));
            _progressFillB = new SolidColorBrush(Color.Parse("#4C6FB3"));
        }
        RaisePropertyChanged(nameof(ProgressFillA));
        RaisePropertyChanged(nameof(ProgressFillB));
    }

    public bool ProgressActive => _mergeRunning;
    public string LogToggleLabel => _logExpanded ? "Hide technical details" : "Show technical details";


    // ==================== Settings ====================

    public bool AutoUpdateEnabled
    {
        get => _settings.AutoUpdateEnabled;
        set { if (_settings.AutoUpdateEnabled != value) { _settings.AutoUpdateEnabled = value; _settings.Save(); RaisePropertyChanged(); } }
    }

    public bool TelemetryEnabled
    {
        get => _settings.TelemetryEnabled;
        set { if (_settings.TelemetryEnabled != value) { _settings.TelemetryEnabled = value; _settings.Save(); RaisePropertyChanged(); } }
    }

    public string StatusStrip { get => _statusStrip; private set => Set(ref _statusStrip, value); }
    /// <summary>Plain-language reason the Start button is unavailable (or a green light when it is).</summary>
    public string StartHint { get => _startHint; private set => Set(ref _startHint, value); }
    public bool StartEnabled { get => _startEnabled; private set => Set(ref _startEnabled, value); }
    public bool StopEnabled { get => _stopEnabled; private set => Set(ref _stopEnabled, value); }
    public bool OpenEnabled { get => _openEnabled; private set => Set(ref _openEnabled, value); }

    // ==================== Commands ====================

    public RelayCommand ToggleThemeCommand { get; }
    public RelayCommand BrowseBaseCommand { get; }
    public RelayCommand BrowseUpdateCommand { get; }
    public RelayCommand BrowseOutputCommand { get; }
    public RelayCommand StartMergeCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand ConfirmStopCommand { get; }
    public RelayCommand KeepGoingCommand { get; }
    public RelayCommand CheckFilesCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand ToggleLogCommand { get; }
    public RelayCommand CopyLogCommand { get; }
    public RelayCommand ToggleSettingsCommand { get; }

    // ==================== Light validation ====================

    void RestartDebounce() { _debounceTimer.Stop(); _debounceTimer.Start(); }

    async void RunLightweightValidation()
    {
        _debounceTimer.Stop();
        _validateCts?.Cancel();
        var cts = new CancellationTokenSource();
        _validateCts = cts;
        string b = Clean(BasePath), u = Clean(UpdatePath), o = Clean(OutputDir);

        try
        {
            PkgInfo? baseInfo = null, updateInfo = null;
            string baseTag = "", updateTag = "";
            await Task.Run(() => CheckFileTag(b, out baseInfo, out baseTag));
            if (cts.IsCancellationRequested) return;
            await Task.Run(() => CheckFileTag(u, out updateInfo, out updateTag));
            if (cts.IsCancellationRequested) return;
            var outputTag = await Task.Run(() => CheckOutputTag(o));
            if (cts.IsCancellationRequested) return;

            bool same = b.Length > 0 && u.Length > 0 && string.Equals(b, u, StringComparison.OrdinalIgnoreCase);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _baseInfo = baseInfo; _updateInfo = updateInfo;
                BaseTagText = baseTag; UpdateTagText = updateTag; OutputTagText = outputTag;
                InputsSameFile = same;
                UpdateStartEnabled();
            });
        }
        catch (OperationCanceledException) { }
        catch { /* validation must never crash the UI */ }
    }

    static bool CheckFileTag(string path, out PkgInfo? info, out string tag)
    {
        info = null;
        tag = "Empty";
        if (string.IsNullOrWhiteSpace(path)) return false;
        tag = "Missing";
        if (!File.Exists(path) && !Directory.Exists(path)) return false;
        if (path.EndsWith(".pkgz", StringComparison.OrdinalIgnoreCase)) { tag = "Not an input"; return false; }
        try
        {
            info = PkgInspector.Inspect(path);
            if (!info.Ok) { tag = "Bad file"; return false; }
            tag = "OK";
            return true;
        }
        catch { tag = "Error"; return false; }
    }

    /// <summary>Checks without creating anything, so half-typed paths never leave stray folders behind.</summary>
    static string CheckOutputTag(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "Empty";
        try
        {
            if (Directory.Exists(dir))
            {
                var probe = Path.Combine(dir, ".pkgmerge-write-test-" + Guid.NewGuid().ToString("N"));
                File.WriteAllBytes(probe, Array.Empty<byte>());
                File.Delete(probe);
                return "Writable";
            }
            var parent = Path.GetDirectoryName(Path.GetFullPath(dir));
            return parent != null && Directory.Exists(parent) ? "Writable" : "Missing";
        }
        catch { return "Not writable"; }
    }

    void UpdateStartEnabled()
    {
        bool valid = BaseTagText == "OK" && UpdateTagText == "OK" && OutputTagText == "Writable"
                     && !InputsSameFile && !MergeRunning;
        StartHint = ComputeStartHint();
        if (Set(ref _startEnabled, valid)) StartMergeCommand.RaiseCanExecuteChanged();
        RaisePropertyChanged(nameof(StartEnabled));
        UpdateStatusStrip();
    }

    string ComputeStartHint()
    {
        if (MergeRunning) return "";
        if (string.IsNullOrWhiteSpace(BasePath)) return "To continue, choose the game file in step 1.";
        if (string.IsNullOrWhiteSpace(UpdatePath)) return "To continue, choose the update file in step 1.";
        if (string.IsNullOrWhiteSpace(OutputDir)) return "To continue, choose where to save the new file in step 1.";
        if (InputsSameFile) return "The game and the update are the same file. Pick two different files.";
        if (BaseTagText != "OK" || UpdateTagText != "OK" || OutputTagText != "Writable")
            return "Fix the item marked in step 1, then you can start.";
        return "Everything looks good.";
    }

    void UpdateOpenEnabled()
    {
        var dir = Clean(OutputDir);
        bool enabled = dir.Length > 0 && (Directory.Exists(dir) || MergeDone);
        if (Set(ref _openEnabled, enabled)) OpenFolderCommand.RaiseCanExecuteChanged();
        RaisePropertyChanged(nameof(OpenEnabled));
    }

    void UpdateStatusStrip()
    {
        string fmt = IsPkgz ? "Compressed .pkgz" : "Standard .pkg";
        if (MergeRunning) StatusStrip = $"Merging… {PercentText}";
        else if (MergeDone) StatusStrip = "Finished. Your file is ready.";
        else if (_startEnabled) StatusStrip = $"Ready to merge. Output type: {fmt}";
        else StatusStrip = StartHint;
    }

    // ==================== Check files ====================

    async void CheckFiles()
    {
        if (!ValidatePaths(out string why)) { Say("bad", "Can't check yet", why); return; }
        if (InputsSameFile) { Say("bad", "Can't check yet", "The game and the update are the same file. Choose different files."); return; }

        PreflightRunning = true;
        CheckEnabled = false;
        Say("info", "Checking your files…", "This usually takes a few seconds.");

        try
        {
            string b = Clean(BasePath), u = Clean(UpdatePath), o = Clean(OutputDir);
            var result = await Task.Run(() => Preflight.Run(b, u, o, IsPkgz));
            if (!result.Ok)
                Say("bad", "Problem found", result.Error ?? "The files could not be checked.");
            else
            {
                string time = FormatDuration(result.EstimatedSeconds);
                string body = $"New file size: {FormatBytes(result.OutputBytes)}\n" +
                              $"Free space on that drive: {FormatBytes(result.FreeBytes)} ({(result.SpaceOk ? "enough" : "not enough")})\n" +
                              $"Estimated time: {time}";
                if (!result.SpaceOk)
                    Say("bad", "Not enough free space", body + "\nFree up some space or choose another folder.");
                else if (!string.IsNullOrWhiteSpace(result.SwapWarning))
                    Say("warn", "Check your files", result.SwapWarning + "\n\n" + body);
                else
                    Say("ok", "Files look good", body);
            }
        }
        catch (Exception ex) { Say("bad", "Problem found", ex.Message); }
        finally
        {
            PreflightRunning = false;
            CheckEnabled = true;
            UpdateStartEnabled();
        }
    }

    // ==================== Merge ====================

    void StartMerge()
    {
        if (_mergeRunning) return;
        if (MergeJob.Instance.Status == JobStatus.Running) return;
        if (!ValidatePaths(out string why)) { Say("bad", "Can't start yet", why); return; }
        if (InputsSameFile) { Say("bad", "Can't start yet", "The game and the update are the same file. Choose different files."); return; }

        MergeRunning = true; MergeDone = false; MergeFailed = false; ConfirmingStop = false;
        UpdateProgressBarColors();
        ProgressValue = 0;
        PhaseText = "Starting";
        PercentText = "0%";
        SpeedText = "Working out speed and time left…";
        LogText = "";
        ClearMessage();
        RaisePropertyChanged(nameof(LogSummary));
        StartMergeCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        UpdateStartEnabled();
        UpdateOpenEnabled();

        bool ok = MergeJob.Instance.Start(_settings, Clean(BasePath), Clean(UpdatePath), Clean(OutputDir),
            recompress: false, verify: false, pkgz: IsPkgz);
        if (!ok)
        {
            MergeRunning = false;
            PhaseText = "Not started";
            PercentText = "";
            SpeedText = "";
            StartMergeCommand.RaiseCanExecuteChanged();
            StopCommand.RaiseCanExecuteChanged();
            Say("bad", "Couldn't start", "The merge could not be started. Please try again.");
            UpdateStartEnabled();
        }
    }

    /// <summary>Stopping throws away work, so it always asks first (Escape never stops a merge by itself).</summary>
    void AskToStop() { if (_mergeRunning) ConfirmingStop = true; }

    void ConfirmStop()
    {
        ConfirmingStop = false;
        MergeJob.Instance.Cancel();
        Say("info", "Stopping…", "The merge will stop after the current block is finished safely.");
    }

    /// <summary>Called by the window for the Escape key: only ever backs out of the stop question.</summary>
    public void DismissStopQuestion() => ConfirmingStop = false;

    void Tick(object? sender, EventArgs e)
    {
        if (_mergeRunning || MergeJob.Instance.Status == JobStatus.Running)
        {
            if (!_mergeRunning)
            {
                MergeRunning = true;
                UpdateProgressBarColors();
                StartMergeCommand.RaiseCanExecuteChanged();
                StopCommand.RaiseCanExecuteChanged();
                UpdateStartEnabled();
            }

            var job = MergeJob.Instance;
            ProgressValue = Math.Clamp(job.Percent, 0, 100);
            PhaseText = string.IsNullOrWhiteSpace(job.PhaseLabel) ? job.Phase : job.PhaseLabel;
            PercentText = job.Percent.ToString("F0") + "%";
            string rate = job.BytesPerSecond is double bps ? FormatBytes((long)bps) + "/s" : "measuring…";
            string eta = job.EtaSeconds is double sec ? FormatDuration(sec) : "working it out…";
            SpeedText = $"Speed: {rate}      Time left: {eta}      Elapsed: {FormatClock(job.ElapsedSeconds ?? 0)}";
            UpdateStatusStrip();

            var logs = string.Join("\n", job.RawLog.Skip(Math.Max(0, job.RawLog.Count - 80)));
            if (LogText != logs) { LogText = logs; RaisePropertyChanged(nameof(LogSummary)); }

            if (job.Status == JobStatus.Done || job.Status == JobStatus.Failed) FinishMerge();
        }
        else if (_mergeRunning) FinishMerge();
    }

    void FinishMerge()
    {
        MergeRunning = false;
        ConfirmingStop = false;
        StartMergeCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();

        var job = MergeJob.Instance;
        bool done = job.Status == JobStatus.Done && !job.Cancelled;
        bool failed = job.Status == JobStatus.Failed && !job.Cancelled;
        MergeDone = done;
        MergeFailed = failed;
        UpdateProgressBarColors();
        RaisePropertyChanged(nameof(ErrorCause));

        if (done)
        {
            ProgressValue = 100;
            PhaseText = "Finished";
            PercentText = "100%";
            SpeedText = "";
            string name = Path.GetFileName(job.OutputPath ?? "");
            string extra = IsPkgz ? "\nRemember to copy your .pkgz reader to the console as well." : "";
            Say("ok", "Done!", $"Your merged file is ready:\n{name}  ({FormatBytes(job.OutputBytes)}){extra}");
        }
        else if (job.Cancelled)
        {
            PhaseText = "Stopped";
            SpeedText = "";
            Say("info", "Stopped", "You stopped the merge. No finished file was kept. You can start again at any time.");
        }
        else
        {
            PhaseText = "Didn't finish";
            SpeedText = "";
            Say("bad", "Something went wrong", (job.ErrorMessage ?? "The merge did not finish.") + "\nOpen “Technical details” below if you need to share the log.");
            LogExpanded = true;
        }

        UpdateOpenEnabled();
        UpdateStartEnabled();
    }

    // ==================== Helpers ====================

    bool ValidatePaths(out string why)
    {
        why = "";
        string b = Clean(BasePath), u = Clean(UpdatePath), o = Clean(OutputDir);
        if (b.Length == 0) { why = "Choose the game file first."; return false; }
        if (!File.Exists(b) && !Directory.Exists(b)) { why = "The game file was not found: " + b; return false; }
        if (u.Length == 0) { why = "Choose the update file first."; return false; }
        if (!File.Exists(u) && !Directory.Exists(u)) { why = "The update file was not found: " + u; return false; }
        if (o.Length == 0) { why = "Choose where to save the new file."; return false; }
        try { Directory.CreateDirectory(o); }
        catch (Exception ex) { why = "That save folder can't be used: " + ex.Message; return false; }
        return true;
    }

    static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
        double v = bytes; int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return v.ToString(i == 0 ? "F0" : "F1") + " " + units[i];
    }

    static string FormatDuration(double seconds)
    {
        if (seconds < 60) return "under a minute";
        if (seconds < 3600) return $"about {Math.Ceiling(seconds / 60):0} min";
        int h = (int)(seconds / 3600), m = (int)Math.Round((seconds % 3600) / 60);
        return m == 0 ? $"about {h} h" : $"about {h} h {m} min";
    }

    static string FormatClock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    // ==================== File pickers ====================

    static Window? MainWindowOrNull() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d ? d.MainWindow : null;

    async Task BrowseBase() { var p = await PickFile("Choose the game file (.pkg)"); if (p != null) BasePath = p; }
    async Task BrowseUpdate() { var p = await PickFile("Choose the update file (.pkg)"); if (p != null) UpdatePath = p; }
    async Task BrowseOutput() { var p = await PickFolder("Choose where to save the new file"); if (p != null) OutputDir = p; }

    static async Task<string?> PickFile(string title)
    {
        try
        {
            var top = MainWindowOrNull();
            if (top == null) return null;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType("PS4 package (*.pkg)") { Patterns = new[] { "*.pkg" } } }
            });
            // TryGetLocalPath returns a real path; Path.AbsolutePath would leave spaces as "%20".
            return files.Count > 0 ? files[0].TryGetLocalPath() : null;
        }
        catch { return null; }
    }

    static async Task<string?> PickFolder(string title)
    {
        try
        {
            var top = MainWindowOrNull();
            if (top == null) return null;
            var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
            return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        }
        catch { return null; }
    }

    void OpenOutputFolder()
    {
        string path = MergeJob.Instance.OutputPath ?? Clean(OutputDir);
        try
        {
            string target = File.Exists(path) ? (Path.GetDirectoryName(Path.GetFullPath(path)) ?? path) : Path.GetFullPath(path);
            if (!Directory.Exists(target)) return;
            string exe = OperatingSystem.IsWindows() ? "explorer.exe" : OperatingSystem.IsMacOS() ? "open" : "xdg-open";
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { target } });
        }
        catch { }
    }

    async void CopyLog()
    {
        try
        {
            string text;
            try { text = string.Join("\n", MergeJob.Instance.RawLog.ToArray()); }
            catch { text = LogText; }
            if (string.IsNullOrWhiteSpace(text)) text = LogText;
            var clipboard = MainWindowOrNull()?.Clipboard;
            if (clipboard == null) return;
            await clipboard.SetTextAsync(text);
            CopyLabel = "Copied";
            await Task.Delay(2000);
            CopyLabel = "Copy log";
        }
        catch { CopyLabel = "Copy log"; }
    }

    public void Dispose()
    {
        _debounceTimer.Stop();
        _tickTimer.Stop();
        _validateCts?.Cancel();
        _validateCts?.Dispose();
    }
}
