using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using DimToOff.Localization;
using DimToOff.Models;
using DimToOff.Native;
using DimToOff.Services;
using DimToOff.UI;

namespace DimToOff;

internal sealed class DimToOffApplicationContext : ApplicationContext
{
    /// <summary>Slack for poll jitter when comparing input timestamps.</summary>
    private const int InputDetectionEpsilonMs = 250;

    private readonly LogService log;
    private readonly SettingsService settingsService;
    private readonly StartupService startupService;
    private readonly AppSettings settings;
    private readonly BrightnessService brightnessService;
    private readonly DisplayPowerService displayPowerService;
    private readonly InputHookService inputHookService;
    private readonly BlackoutService blackoutService;
    private readonly IdleWatchService idleWatchService;
    private readonly PowerKeepAliveService powerKeepAliveService;
    private readonly ScreenSaverGuardService screenSaverGuardService;
    private readonly UpdateCheckService updateCheckService;
    private readonly UiCommandService uiCommandService;
    private readonly TrayIconManager trayIconManager;
    private readonly Form messageWindow;
    private readonly int uiThreadId;
    private readonly object stateLock = new();
    private readonly object winUiProcessLock = new();
    private readonly List<Process> winUiProcesses = new();
    private Process? settingsProcess;
    private CancellationTokenSource? debounceCts;
    private CancellationTokenSource? brightnessSaveCts;
    private CancellationTokenSource? updateCheckCts;
    private CancellationTokenSource? brightnessGuardRestoreCts;
    private AppState state = AppState.Idle;
    private BlackoutTrigger blackoutTrigger = BlackoutTrigger.Manual;
    private int lastUsableBrightness;
    private int lastStableBrightness;
    private int brightnessGuardTarget;
    private DateTimeOffset lastOffTime;
    private long blackoutLastInputTick;
    private string idleHoldReason = string.Empty;
    private DateTimeOffset brightnessGuardArmedUntil = DateTimeOffset.MinValue;
    private DateTimeOffset suppressBrightnessGuardUntil = DateTimeOffset.MinValue;
    private DateTimeOffset suppressAutoOffUntil = DateTimeOffset.MinValue;
    private bool disposed;

    public DimToOffApplicationContext()
    {
        uiThreadId = Environment.CurrentManagedThreadId;
        log = new LogService();
        settingsService = new SettingsService(log);
        startupService = new StartupService(log);
        settings = settingsService.Load();
        settings.StartWithWindows = startupService.IsEnabled();
        settingsService.Save(settings);
        lastUsableBrightness = settings.DefaultRestoreBrightness;

        brightnessService = new BrightnessService(log);
        displayPowerService = new DisplayPowerService(log);
        inputHookService = new InputHookService(log);
        blackoutService = new BlackoutService(log);
        idleWatchService = new IdleWatchService(log);
        powerKeepAliveService = new PowerKeepAliveService(log);
        screenSaverGuardService = new ScreenSaverGuardService(log);
        updateCheckService = new UpdateCheckService(log);
        uiCommandService = new UiCommandService(log);
        trayIconManager = new TrayIconManager(settings, settingsService);
        var hiddenMessageWindow = new HiddenMessageWindow(log);
        hiddenMessageWindow.PowerModeMayHaveChanged += OnPowerModeMayHaveChanged;
        messageWindow = hiddenMessageWindow;
        _ = messageWindow.Handle;

        brightnessService.BrightnessChanged += OnBrightnessChanged;
        inputHookService.UserInputDetected += OnUserInputDetected;
        blackoutService.UserInputDetected += OnUserInputDetected;
        idleWatchService.Tick += OnIdleTick;
        screenSaverGuardService.ScreenTaken += OnScreenTaken;
        trayIconManager.SettingsRequested += (_, _) => ShowSettings();
        trayIconManager.TrayMenuRequested += (_, _) => ShowTrayMenu();
        trayIconManager.BalloonUrlRequested += OnBalloonUrlRequested;
        uiCommandService.CommandReceived += OnUiCommandReceived;

        log.Info("DimToOff started");
        InitializeBrightness();
        uiCommandService.Start();
        brightnessService.StartWatching();
        idleWatchService.Start();
        UpdateKeepAliveMode();
        RestartUpdateChecks();
    }

    private void InitializeBrightness()
    {
        int? current = brightnessService.GetCurrentBrightness();
        if (current.HasValue && IsComfortableBrightness(current.Value))
        {
            lastUsableBrightness = current.Value;
            lastStableBrightness = current.Value;
            log.Info($"Initial last usable brightness: {lastUsableBrightness}%");
        }
        else if (current.HasValue && IsAboveOffThreshold(current.Value))
        {
            lastStableBrightness = current.Value;
            log.Info($"Initial brightness for power-mode guard: {lastStableBrightness}%");
        }
        else
        {
            lastStableBrightness = settings.DefaultRestoreBrightness;
            log.Info($"Initial brightness is unavailable or below threshold. Default restore brightness will be used: {lastUsableBrightness}%");
        }
    }

    private void OnBrightnessChanged(object? sender, int brightness)
    {
        bool restoreBecauseBrightnessReturned = false;
        int? brightnessGuardRestoreTarget = null;

        lock (stateLock)
        {
            if (!settings.Enabled)
            {
                return;
            }

            if (TryHandlePowerModeBrightnessChangeLocked(brightness, out int guardTarget))
            {
                brightnessGuardRestoreTarget = guardTarget;
            }
            else if (state == AppState.DisplayOffByApp && brightness > settings.OffThreshold)
            {
                state = AppState.RestoringBrightness;
                restoreBecauseBrightnessReturned = true;
            }
            else if (state is AppState.Cooldown or AppState.RestoringBrightness)
            {
                return;
            }
            else if (brightness > settings.OffThreshold)
            {
                ScheduleStableBrightnessCommit(brightness);
                CancelPendingDisplayOff();
                state = AppState.Idle;
                return;
            }
            else if (brightness <= settings.OffThreshold && state == AppState.Idle)
            {
                CancelPendingBrightnessSave();
                if (!settings.BrightnessBlackoutEnabled)
                {
                    return;
                }

                if (DateTimeOffset.Now < suppressAutoOffUntil)
                {
                    log.Info("Auto-off ignored during restore safety window");
                    return;
                }

                state = AppState.PendingDisplayOff;
                StartDebounceTimer();
            }
        }

        if (brightnessGuardRestoreTarget.HasValue)
        {
            QueueToUiThread(async () => await RestoreBrightnessForPowerModeGuardAsync(brightnessGuardRestoreTarget.Value));
            return;
        }

        if (restoreBecauseBrightnessReturned)
        {
            log.Info($"Brightness returned to {brightness}%, hiding blackout");
            QueueToUiThread(async () => await RestoreFromBrightnessChangeAsync());
        }
    }

    private void ShowSettings()
    {
        if (TryActivateExistingSettings())
        {
            return;
        }

        LaunchWinUiSurface("--settings", reloadSettingsOnExit: true, trackAsSettings: true);
    }

    private void ShowTrayMenu()
    {
        LaunchWinUiSurface("--tray-menu", reloadSettingsOnExit: false);
    }

    private bool TryActivateExistingSettings()
    {
        Process? process;
        lock (winUiProcessLock)
        {
            process = settingsProcess;
            if (process is null)
            {
                return false;
            }

            if (process.HasExited)
            {
                winUiProcesses.Remove(process);
                settingsProcess = null;
                process.Dispose();
                return false;
            }
        }

        WindowActivationService.TryActivate(process, log);
        return true;
    }

    private void LaunchWinUiSurface(string mode, bool reloadSettingsOnExit, bool trackAsSettings = false)
    {
        string? settingsAppPath = ResolveSettingsAppPath();
        if (settingsAppPath is null)
        {
            trayIconManager.ShowError(
                "DimToOff",
                Loc.T(
                    "The WinUI settings app could not be found. Build or publish the full solution.",
                    "找不到 WinUI 设置程序，请构建或发布完整解决方案。"));
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = settingsAppPath,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(mode);
            startInfo.ArgumentList.Add("--main-exe");
            startInfo.ArgumentList.Add(Application.ExecutablePath);
            startInfo.ArgumentList.Add("--pipe");
            startInfo.ArgumentList.Add(UiCommandService.PipeName);

            Process? process = Process.Start(startInfo);
            if (process is not null)
            {
                process.EnableRaisingEvents = true;
                TrackWinUiProcess(process, trackAsSettings);
                if (reloadSettingsOnExit)
                {
                    process.Exited += (_, _) =>
                    {
                        if (!disposed)
                        {
                            QueueToUiThread(ReloadSettingsFromDisk);
                        }
                    };
                }
            }
        }
        catch (Exception ex)
        {
            log.Error("Failed to launch WinUI surface", ex);
            trayIconManager.ShowError(
                "DimToOff",
                Loc.T(
                    "Failed to open the WinUI interface. See the log for details.",
                    "无法打开 WinUI 界面，请查看日志了解详情。"));
        }
    }

    private void TrackWinUiProcess(Process process, bool trackAsSettings)
    {
        lock (winUiProcessLock)
        {
            winUiProcesses.Add(process);
            if (trackAsSettings)
            {
                settingsProcess = process;
            }
        }

        process.Exited += (_, _) =>
        {
            bool shouldDispose;
            lock (winUiProcessLock)
            {
                shouldDispose = winUiProcesses.Remove(process);
                if (ReferenceEquals(settingsProcess, process))
                {
                    settingsProcess = null;
                }
            }

            if (shouldDispose)
            {
                process.Dispose();
            }
        };
    }

    private void CloseWinUiSurfaces()
    {
        Process[] processes;
        lock (winUiProcessLock)
        {
            processes = winUiProcesses.ToArray();
            winUiProcesses.Clear();
            settingsProcess = null;
        }

        foreach (Process process in processes)
        {
            try
            {
                if (process.HasExited)
                {
                    process.Dispose();
                    continue;
                }

                if (process.CloseMainWindow() && process.WaitForExit(800))
                {
                    process.Dispose();
                    continue;
                }

                process.Kill(entireProcessTree: true);
                process.WaitForExit(800);
                process.Dispose();
            }
            catch (Exception ex)
            {
                log.Error("Failed to close WinUI surface during exit", ex);
            }
        }
    }

    private static string? ResolveSettingsAppPath()
    {
        string sameFolderPath = Path.Combine(AppContext.BaseDirectory, "DimToOff.Settings.exe");
        if (File.Exists(sameFolderPath))
        {
            return sameFolderPath;
        }

#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        string projectOutputPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "DimToOff.Settings",
            "bin",
            configuration,
            "net8.0-windows10.0.19041.0",
            "DimToOff.Settings.exe"));

        if (File.Exists(projectOutputPath))
        {
            return projectOutputPath;
        }

        string ridOutputPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "DimToOff.Settings",
            "bin",
            configuration,
            "net8.0-windows10.0.19041.0",
            "win-x64",
            "DimToOff.Settings.exe"));

        return File.Exists(ridOutputPath) ? ridOutputPath : null;
    }

    private void OnUiCommandReceived(object? sender, string command)
    {
        QueueToUiThread(() => HandleUiCommand(command));
    }

    private void HandleUiCommand(string command)
    {
        string[] parts = command.Split('=', 2, StringSplitOptions.TrimEntries);
        string name = parts[0].ToLowerInvariant();
        string value = parts.Length > 1 ? parts[1] : string.Empty;

        switch (name)
        {
            case "blank":
                TurnDisplayOffByApp(BlackoutTrigger.Manual);
                break;
            case "restore":
                _ = RestoreBrightnessAfterWakeAsync();
                break;
            case "settings":
                ShowSettings();
                break;
            case "reload-settings":
                ReloadSettingsFromDisk();
                break;
            case "check-updates":
                _ = CheckForUpdatesAsync(manual: true);
                break;
            case "set-enabled" when bool.TryParse(value, out bool enabled):
                settings.Enabled = enabled;
                settingsService.Save(settings);
                trayIconManager.RefreshSettings();
                break;
            case "set-startup" when bool.TryParse(value, out bool startWithWindows):
                startupService.SetEnabled(startWithWindows);
                settings.StartWithWindows = startupService.IsEnabled();
                settingsService.Save(settings);
                trayIconManager.RefreshSettings();
                break;
            case "about":
                ShowAbout();
                break;
            case "exit":
                ExitThread();
                break;
            default:
                log.Info($"Unknown UI command ignored: {command}");
                break;
        }
    }

    private void ReloadSettingsFromDisk()
    {
        AppSettings updated = settingsService.Load();
        updated.StartWithWindows = startupService.IsEnabled();
        ApplySettings(updated);
        settingsService.Save(settings);
        trayIconManager.RefreshSettings();
        log.Info("Settings reloaded from WinUI");
    }

    private void ApplySettings(AppSettings updated)
    {
        bool updateSettingsChanged =
            settings.CheckForUpdates != updated.CheckForUpdates ||
            settings.UpdateCheckIntervalHours != updated.UpdateCheckIntervalHours;

        settings.Enabled = updated.Enabled;
        settings.BrightnessBlackoutEnabled = updated.BrightnessBlackoutEnabled;
        settings.OffThreshold = updated.OffThreshold;
        settings.DebounceMs = updated.DebounceMs;
        settings.CooldownMs = updated.CooldownMs;
        settings.IgnoreInputMs = updated.IgnoreInputMs;
        settings.BrightnessSaveStableMs = updated.BrightnessSaveStableMs;
        settings.FadeToBlackMs = updated.FadeToBlackMs;
        settings.DisplayOffMode = updated.DisplayOffMode;
        settings.RestoreMode = updated.RestoreMode;
        settings.MinimumRestoreBrightness = updated.MinimumRestoreBrightness;
        settings.DefaultRestoreBrightness = updated.DefaultRestoreBrightness;
        settings.StartWithWindows = updated.StartWithWindows;
        settings.ShowErrorNotifications = updated.ShowErrorNotifications;
        settings.CheckForUpdates = updated.CheckForUpdates;
        settings.UpdateCheckIntervalHours = updated.UpdateCheckIntervalHours;
        settings.LastUpdateCheckUtc = updated.LastUpdateCheckUtc;
        settings.LastNotifiedUpdateVersion = updated.LastNotifiedUpdateVersion;
        settings.PreserveBrightnessOnPowerModeChange = updated.PreserveBrightnessOnPowerModeChange;
        settings.BrightnessGuardWindowMs = updated.BrightnessGuardWindowMs;
        settings.BrightnessGuardTolerancePercent = updated.BrightnessGuardTolerancePercent;
        settings.IdleBlackoutEnabled = updated.IdleBlackoutEnabled;
        settings.IdleTimeoutPluggedInSeconds = updated.IdleTimeoutPluggedInSeconds;
        settings.IdleTimeoutOnBatterySeconds = updated.IdleTimeoutOnBatterySeconds;
        settings.IdleRespectAppDisplayRequests = updated.IdleRespectAppDisplayRequests;
        settings.IdleSkipWhileFullscreenApp = updated.IdleSkipWhileFullscreenApp;
        settings.IdleSkipWhenExternalMonitorConnected = updated.IdleSkipWhenExternalMonitorConnected;
        settings.ScreenSaverGuardEnabled = updated.ScreenSaverGuardEnabled;
        settings.ScreenSaverGuardScope = updated.ScreenSaverGuardScope;
        settings.ScreenSaverGuardSuspendsWindowsScreenSaver = updated.ScreenSaverGuardSuspendsWindowsScreenSaver;

        if (updateSettingsChanged)
        {
            RestartUpdateChecks();
        }

        UpdateKeepAliveMode();
    }

    private void ShowAbout()
    {
        LaunchWinUiSurface("--about", reloadSettingsOnExit: false);
    }

    private void OnPowerModeMayHaveChanged(object? sender, EventArgs e)
    {
        UpdateKeepAliveMode();
        trayIconManager.RefreshSettings();

        if (!settings.Enabled || !settings.PreserveBrightnessOnPowerModeChange)
        {
            return;
        }

        int? current = brightnessService.GetCurrentBrightness();
        int target = IsAboveOffThreshold(lastStableBrightness)
            ? lastStableBrightness
            : current ?? settings.DefaultRestoreBrightness;
        int? restoreTarget = null;

        if (!IsAboveOffThreshold(target))
        {
            log.Info("Brightness guard was not armed because no usable brightness is known");
            return;
        }

        lock (stateLock)
        {
            if (state is AppState.DisplayOffByApp or AppState.RestoringBrightness)
            {
                return;
            }

            brightnessGuardTarget = Math.Clamp(target, 0, 100);
            brightnessGuardArmedUntil = DateTimeOffset.Now.AddMilliseconds(settings.BrightnessGuardWindowMs);

            if (current.HasValue && TryHandlePowerModeBrightnessChangeLocked(current.Value, out int guardTarget))
            {
                restoreTarget = guardTarget;
            }
        }

        string currentText = current.HasValue ? $"{current.Value}%" : "unknown";
        log.Info($"Brightness guard armed after power mode change. Target={target}%, current={currentText}");

        if (restoreTarget.HasValue)
        {
            QueueToUiThread(async () => await RestoreBrightnessForPowerModeGuardAsync(restoreTarget.Value));
        }
    }

    private void OnBalloonUrlRequested(object? sender, string url)
    {
        OpenUrl(url);
    }

    private void RestartUpdateChecks()
    {
        updateCheckCts?.Cancel();
        updateCheckCts?.Dispose();
        updateCheckCts = null;

        if (!settings.CheckForUpdates)
        {
            return;
        }

        updateCheckCts = new CancellationTokenSource();
        CancellationToken token = updateCheckCts.Token;
        _ = Task.Run(async () => await UpdateCheckLoopAsync(token), token);
    }

    private async Task UpdateCheckLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(GetDelayUntilNextUpdateCheck(), token);

                if (ShouldCheckForUpdates())
                {
                    await CheckForUpdatesAsync(manual: false, token);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            log.Error("Update check loop failed", ex);
        }
    }

    private bool ShouldCheckForUpdates()
    {
        if (!settings.CheckForUpdates)
        {
            return false;
        }

        if (!settings.LastUpdateCheckUtc.HasValue)
        {
            return true;
        }

        int intervalHours = Math.Clamp(settings.UpdateCheckIntervalHours, 1, 168);
        return DateTimeOffset.UtcNow - settings.LastUpdateCheckUtc.Value >= TimeSpan.FromHours(intervalHours);
    }

    private TimeSpan GetDelayUntilNextUpdateCheck()
    {
        if (!settings.LastUpdateCheckUtc.HasValue)
        {
            return TimeSpan.FromSeconds(10);
        }

        int intervalHours = Math.Clamp(settings.UpdateCheckIntervalHours, 1, 168);
        DateTimeOffset nextCheck = settings.LastUpdateCheckUtc.Value.AddHours(intervalHours);
        TimeSpan delay = nextCheck - DateTimeOffset.UtcNow;
        return delay <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : delay;
    }

    private async Task CheckForUpdatesAsync(bool manual, CancellationToken cancellationToken = default)
    {
        if (!manual && !settings.CheckForUpdates)
        {
            return;
        }

        UpdateCheckResult result = await updateCheckService.CheckAsync(cancellationToken);
        settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow;

        if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Update is not null)
        {
            bool alreadyNotified = string.Equals(
                settings.LastNotifiedUpdateVersion,
                result.Update.TagName,
                StringComparison.OrdinalIgnoreCase);

            if (manual || !alreadyNotified)
            {
                QueueToUiThread(() => trayIconManager.ShowUpdateAvailable(result.Update));
                settings.LastNotifiedUpdateVersion = result.Update.TagName;
                log.Info($"Update available: {result.Update.TagName} ({result.Update.ReleaseUrl})");
            }
        }
        else if (manual && result.Status == UpdateCheckStatus.NoUpdate)
        {
            QueueToUiThread(() => trayIconManager.ShowInformation(
                Loc.T("DimToOff is up to date", "DimToOff 已是最新版本"),
                Loc.F("Current version: {0}", "当前版本：{0}", UpdateCheckService.GetCurrentVersionText())));
            log.Info($"Update check completed: current version {UpdateCheckService.GetCurrentVersionText()} is up to date");
        }
        else if (manual && result.Status == UpdateCheckStatus.Failed)
        {
            QueueToUiThread(() => trayIconManager.ShowError(
                Loc.T("DimToOff update check failed", "DimToOff 检查更新失败"),
                result.ErrorMessage ?? Loc.T("Could not check GitHub Releases.", "无法检查 GitHub Releases。"),
                force: true));
        }

        settingsService.Save(settings);
        trayIconManager.RefreshSettings();
    }

    private static void OpenUrl(string url)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = url,
            UseShellExecute = true
        });
    }

    private bool TryHandlePowerModeBrightnessChangeLocked(int brightness, out int target)
    {
        target = 0;

        if (!settings.PreserveBrightnessOnPowerModeChange ||
            DateTimeOffset.Now > brightnessGuardArmedUntil ||
            DateTimeOffset.Now < suppressBrightnessGuardUntil ||
            state is AppState.DisplayOffByApp or AppState.RestoringBrightness)
        {
            return false;
        }

        int candidate = brightnessGuardTarget;
        if (!IsAboveOffThreshold(candidate))
        {
            return false;
        }

        int tolerance = Math.Clamp(settings.BrightnessGuardTolerancePercent, 1, 20);
        if (Math.Abs(brightness - candidate) < tolerance)
        {
            return false;
        }

        target = candidate;
        state = AppState.Cooldown;
        brightnessGuardArmedUntil = DateTimeOffset.MinValue;
        suppressBrightnessGuardUntil = DateTimeOffset.Now.AddSeconds(5);
        suppressAutoOffUntil = DateTimeOffset.Now.AddSeconds(5);
        CancelPendingDisplayOff();
        CancelPendingBrightnessSave();
        log.Info($"Brightness guard restoring {brightness}% back to {target}% after power mode change");
        return true;
    }

    private async Task RestoreBrightnessForPowerModeGuardAsync(int target)
    {
        CancelPendingBrightnessGuardRestore();
        var restoreCts = new CancellationTokenSource();
        brightnessGuardRestoreCts = restoreCts;
        CancellationToken token = restoreCts.Token;

        try
        {
            await Task.Delay(350, token);
            await Task.Run(() => brightnessService.SetBrightness(target), token);
            lastStableBrightness = target;
            if (IsComfortableBrightness(target))
            {
                lastUsableBrightness = target;
            }

            await Task.Delay(settings.CooldownMs, token);

            lock (stateLock)
            {
                state = AppState.Idle;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            log.Error("Failed to restore brightness after power mode change", ex);

            lock (stateLock)
            {
                state = AppState.Idle;
            }
        }
        finally
        {
            if (ReferenceEquals(brightnessGuardRestoreCts, restoreCts))
            {
                brightnessGuardRestoreCts = null;
                restoreCts.Dispose();
            }
        }
    }

    private void StartDebounceTimer()
    {
        CancelPendingDisplayOff();
        debounceCts = new CancellationTokenSource();
        CancellationToken token = debounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(settings.DebounceMs, token);
                if (token.IsCancellationRequested)
                {
                    return;
                }

                int? current = brightnessService.GetCurrentBrightness();
                if (current.HasValue && current.Value <= settings.OffThreshold)
                {
                    PostToUiThread(() => TurnDisplayOffByApp(BlackoutTrigger.Brightness));
                    return;
                }

                lock (stateLock)
                {
                    state = AppState.Idle;
                }
            }
            catch (TaskCanceledException)
            {
            }
            catch (Exception ex)
            {
                log.Error("Debounce timer failed", ex);
                lock (stateLock)
                {
                    state = AppState.Idle;
                }
            }
        });
    }

    private void TurnDisplayOffByApp(BlackoutTrigger trigger)
    {
        lock (stateLock)
        {
            if (!settings.Enabled)
            {
                state = AppState.Idle;
                return;
            }

            if (state is AppState.DisplayOffByApp or AppState.RestoringBrightness or AppState.Cooldown)
            {
                return;
            }

            state = AppState.DisplayOffByApp;
            blackoutTrigger = trigger;
            lastOffTime = DateTimeOffset.Now;
        }

        log.Info($"Blanking the screen ({trigger})");

        CancelPendingDisplayOff();
        CancelPendingBrightnessSave();
        blackoutLastInputTick = GetLastInputTick();
        idleHoldReason = string.Empty;
        idleWatchService.SetWakeWatchEnabled(true);
        UpdateKeepAliveMode();

        if (UseBlackoutMode())
        {
            blackoutService.Show(settings.FadeToBlackMs);
        }
        else
        {
            inputHookService.Start();
            displayPowerService.TurnOffDisplay();
        }
    }

    /// <summary>
    /// Runs once a second. While the idle takeover is on, Windows never reaches its own
    /// display-off or sleep timeout, so this is what blanks the screen instead, and what
    /// notices the user coming back.
    /// </summary>
    private void OnIdleTick(object? sender, TimeSpan idleTime)
    {
        AppState currentState;
        DateTimeOffset suppressUntil;
        lock (stateLock)
        {
            currentState = state;
            suppressUntil = suppressAutoOffUntil;
        }

        if (currentState == AppState.DisplayOffByApp)
        {
            if (HasUserInputSinceBlackout(idleTime))
            {
                OnUserInputDetected(this, EventArgs.Empty);
            }

            return;
        }

        UpdateKeepAliveMode();

        if (currentState != AppState.Idle || !IsIdleTakeoverActive())
        {
            return;
        }

        int timeoutSeconds = GetIdleTimeoutSeconds();
        if (idleTime.TotalSeconds < timeoutSeconds || DateTimeOffset.Now < suppressUntil)
        {
            return;
        }

        if (TryGetIdleHoldReason(out string reason))
        {
            if (!string.Equals(idleHoldReason, reason, StringComparison.Ordinal))
            {
                idleHoldReason = reason;
                log.Info($"Idle blackout postponed because {reason}");
            }

            return;
        }

        idleHoldReason = string.Empty;
        log.Info($"Idle timeout of {timeoutSeconds}s reached");
        TurnDisplayOffByApp(BlackoutTrigger.Idle);
    }

    /// <summary>
    /// True once the user has produced real input after the screen was blanked. Comparing
    /// input timestamps keeps synthesized mouse traffic from waking the screen by itself.
    /// </summary>
    private bool HasUserInputSinceBlackout(TimeSpan idleTime)
    {
        if ((DateTimeOffset.Now - lastOffTime).TotalMilliseconds < settings.IgnoreInputMs)
        {
            return false;
        }

        long lastInputTick = Environment.TickCount64 - (long)idleTime.TotalMilliseconds;
        return lastInputTick - blackoutLastInputTick > InputDetectionEpsilonMs;
    }

    private static long GetLastInputTick() =>
        Environment.TickCount64 - (long)IdleWatchService.GetIdleTime().TotalMilliseconds;

    /// <summary>
    /// Decides how much of the Windows idle policy DimToOff currently overrides.
    /// Nothing is held continuously, so quitting the app hands the policy straight back.
    /// </summary>
    private void UpdateKeepAliveMode()
    {
        AppState currentState;
        lock (stateLock)
        {
            currentState = state;
        }

        KeepAliveMode mode;
        if (currentState == AppState.DisplayOffByApp)
        {
            // The overlay is what the user sees as "screen off", so the panel stays powered.
            mode = UseBlackoutMode() ? KeepAliveMode.DisplayAndSystem : KeepAliveMode.SystemOnly;
        }
        else
        {
            mode = IsIdleTakeoverActive() ? KeepAliveMode.DisplayAndSystem : KeepAliveMode.Off;
        }

        powerKeepAliveService.SetMode(mode);
        UpdateScreenSaverGuard(currentState);
    }

    /// <summary>
    /// Decides how much of the screen DimToOff currently defends. The Windows screen saver can
    /// be held off for the whole session, but only the black overlay can be put back in front
    /// of an OEM burn-in saver, so the sweep runs only while that overlay is up.
    /// </summary>
    private void UpdateScreenSaverGuard(AppState currentState)
    {
        screenSaverGuardService.SuspendsWindowsScreenSaver =
            settings.ScreenSaverGuardSuspendsWindowsScreenSaver;

        bool blanked = currentState == AppState.DisplayOffByApp;
        bool guarding = settings.Enabled &&
            settings.ScreenSaverGuardEnabled &&
            (GuardsWholeSession() || blanked);

        screenSaverGuardService.SetActive(guarding);
        screenSaverGuardService.SetWatchingBlackout(guarding && blanked && UseBlackoutMode());
    }

    private bool GuardsWholeSession() =>
        string.Equals(settings.ScreenSaverGuardScope, "WhileRunning", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Something put itself in front of the black screen, most often an OEM burn-in saver.
    /// Putting the overlay back on top hides it again, and screen savers give up once they
    /// lose the front.
    /// </summary>
    private void OnScreenTaken(object? sender, string intruder)
    {
        lock (stateLock)
        {
            if (state != AppState.DisplayOffByApp)
            {
                return;
            }
        }

        blackoutService.ReclaimScreen();
    }

    private bool IsIdleTakeoverActive()
    {
        if (!settings.Enabled || !settings.IdleBlackoutEnabled || GetIdleTimeoutSeconds() <= 0)
        {
            return false;
        }

        return !settings.IdleSkipWhenExternalMonitorConnected || !IsExternalMonitorConnected();
    }

    private int GetIdleTimeoutSeconds() =>
        SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline
            ? settings.IdleTimeoutOnBatterySeconds
            : settings.IdleTimeoutPluggedInSeconds;

    private bool TryGetIdleHoldReason(out string reason)
    {
        if (settings.IdleSkipWhileFullscreenApp && IsFullscreenAppActive())
        {
            reason = "a fullscreen app is in the foreground";
            return true;
        }

        if (settings.IdleRespectAppDisplayRequests && powerKeepAliveService.IsDisplayRequestedByAnotherApp())
        {
            reason = "another app is keeping the display on";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    private static bool IsFullscreenAppActive()
    {
        if (Shell32.SHQueryUserNotificationState(out Shell32.UserNotificationState state) != 0)
        {
            return false;
        }

        return state is Shell32.UserNotificationState.Busy
            or Shell32.UserNotificationState.RunningDirect3DFullScreen
            or Shell32.UserNotificationState.PresentationMode;
    }

    private static bool IsExternalMonitorConnected() => Screen.AllScreens.Length > 1;

    private void OnUserInputDetected(object? sender, EventArgs e)
    {
        lock (stateLock)
        {
            if (state != AppState.DisplayOffByApp)
            {
                return;
            }

            if ((DateTimeOffset.Now - lastOffTime).TotalMilliseconds < settings.IgnoreInputMs)
            {
                return;
            }

            state = AppState.RestoringBrightness;
        }

        QueueToUiThread(async () => await RestoreBrightnessAfterWakeAsync());
    }

    private async Task RestoreBrightnessAfterWakeAsync()
    {
        lock (stateLock)
        {
            if (state != AppState.RestoringBrightness)
            {
                state = AppState.RestoringBrightness;
            }
        }

        try
        {
            if (UseBlackoutMode())
            {
                blackoutService.Hide();
                await Task.Delay(100);
            }
            else
            {
                inputHookService.Stop();
                displayPowerService.TurnOnDisplay();
                await Task.Delay(700);
            }

            // Idle and manual blanking never touched the panel brightness, so waking must not either.
            if (blackoutTrigger == BlackoutTrigger.Brightness)
            {
                int target = CalculateRestoreBrightness();
                await Task.Run(() => brightnessService.SetBrightness(target));
            }

            idleWatchService.SetWakeWatchEnabled(false);

            lock (stateLock)
            {
                state = AppState.Cooldown;
                suppressAutoOffUntil = DateTimeOffset.Now.AddSeconds(5);
            }

            UpdateKeepAliveMode();

            await Task.Delay(settings.CooldownMs);

            lock (stateLock)
            {
                state = AppState.Idle;
            }
        }
        catch (Exception ex)
        {
            log.Error("Failed to restore brightness", ex);
            blackoutService.Hide();
            idleWatchService.SetWakeWatchEnabled(false);
            UpdateKeepAliveMode();
            trayIconManager.ShowError(
                "DimToOff",
                Loc.T(
                    "Failed to restore brightness. See the log for details.",
                    "恢复亮度失败，请查看日志了解详情。"));

            lock (stateLock)
            {
                suppressAutoOffUntil = DateTimeOffset.Now.AddSeconds(10);
                state = AppState.Idle;
            }
        }
    }

    private async Task RestoreFromBrightnessChangeAsync()
    {
        try
        {
            if (!UseBlackoutMode())
            {
                inputHookService.Stop();
            }

            blackoutService.Hide();
            idleWatchService.SetWakeWatchEnabled(false);

            lock (stateLock)
            {
                state = AppState.Cooldown;
                suppressAutoOffUntil = DateTimeOffset.Now.AddSeconds(2);
            }

            UpdateKeepAliveMode();

            await Task.Delay(settings.CooldownMs);

            lock (stateLock)
            {
                state = AppState.Idle;
            }
        }
        catch (Exception ex)
        {
            log.Error("Failed to hide blackout after brightness returned", ex);
            blackoutService.Hide();
            idleWatchService.SetWakeWatchEnabled(false);
            UpdateKeepAliveMode();

            lock (stateLock)
            {
                suppressAutoOffUntil = DateTimeOffset.Now.AddSeconds(10);
                state = AppState.Idle;
            }
        }
    }

    private int CalculateRestoreBrightness()
    {
        int target = lastUsableBrightness;

        if (target <= settings.OffThreshold)
        {
            target = settings.DefaultRestoreBrightness;
        }

        if (string.Equals(settings.RestoreMode, "LastUsableWithMinimum", StringComparison.OrdinalIgnoreCase))
        {
            target = Math.Max(target, settings.MinimumRestoreBrightness);
        }

        return Math.Clamp(target, 0, 100);
    }

    private bool IsComfortableBrightness(int brightness) =>
        brightness >= Math.Max(settings.OffThreshold + 1, settings.MinimumRestoreBrightness);

    private bool IsAboveOffThreshold(int brightness) =>
        brightness > settings.OffThreshold;

    private bool UseBlackoutMode() =>
        string.Equals(settings.DisplayOffMode, "Blackout", StringComparison.OrdinalIgnoreCase);

    private void CancelPendingDisplayOff()
    {
        debounceCts?.Cancel();
        debounceCts?.Dispose();
        debounceCts = null;
    }

    private void ScheduleStableBrightnessCommit(int brightness)
    {
        CancelPendingBrightnessSave();
        brightnessSaveCts = new CancellationTokenSource();
        CancellationToken token = brightnessSaveCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(settings.BrightnessSaveStableMs, token);
                if (token.IsCancellationRequested)
                {
                    return;
                }

                int? current = brightnessService.GetCurrentBrightness();
                if (!current.HasValue || current.Value != brightness || !IsAboveOffThreshold(current.Value))
                {
                    return;
                }

                lock (stateLock)
                {
                    if (state == AppState.Idle)
                    {
                        lastStableBrightness = brightness;
                        if (IsComfortableBrightness(brightness))
                        {
                            lastUsableBrightness = brightness;
                            log.Info($"Last usable brightness committed after stable delay: {lastUsableBrightness}%");
                        }
                        else
                        {
                            log.Info($"Last stable brightness committed for power-mode guard: {lastStableBrightness}%");
                        }
                    }
                }
            }
            catch (TaskCanceledException)
            {
            }
            catch (Exception ex)
            {
                log.Error("Failed to commit stable brightness", ex);
            }
        });
    }

    private void CancelPendingBrightnessSave()
    {
        brightnessSaveCts?.Cancel();
        brightnessSaveCts?.Dispose();
        brightnessSaveCts = null;
    }

    private void CancelPendingBrightnessGuardRestore()
    {
        brightnessGuardRestoreCts?.Cancel();
        brightnessGuardRestoreCts?.Dispose();
        brightnessGuardRestoreCts = null;
    }

    private void PostToUiThread(Action action)
    {
        if (Environment.CurrentManagedThreadId == uiThreadId)
        {
            action();
            return;
        }

        if (!messageWindow.IsHandleCreated)
        {
            log.Error("UI invoker handle is not available; action was not posted");
            return;
        }

        try
        {
            messageWindow.BeginInvoke(action);
        }
        catch (InvalidOperationException ex)
        {
            log.Error("Failed to post action to UI thread", ex);
        }
    }

    private void QueueToUiThread(Action action)
    {
        if (!messageWindow.IsHandleCreated)
        {
            log.Error("UI invoker handle is not available; action was not queued");
            return;
        }

        try
        {
            messageWindow.BeginInvoke(action);
        }
        catch (InvalidOperationException ex)
        {
            log.Error("Failed to queue action to UI thread", ex);
        }
    }

    protected override void ExitThreadCore()
    {
        Dispose();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposed)
        {
            return;
        }

        disposed = true;

        if (disposing)
        {
            log.Info("DimToOff stopping");
            CancelPendingDisplayOff();
            CancelPendingBrightnessSave();
            CancelPendingBrightnessGuardRestore();
            updateCheckCts?.Cancel();
            updateCheckCts?.Dispose();
            updateCheckCts = null;
            CloseWinUiSurfaces();
            brightnessService.BrightnessChanged -= OnBrightnessChanged;
            inputHookService.UserInputDetected -= OnUserInputDetected;
            blackoutService.UserInputDetected -= OnUserInputDetected;
            idleWatchService.Tick -= OnIdleTick;
            screenSaverGuardService.ScreenTaken -= OnScreenTaken;
            trayIconManager.BalloonUrlRequested -= OnBalloonUrlRequested;
            uiCommandService.CommandReceived -= OnUiCommandReceived;
            if (messageWindow is HiddenMessageWindow hiddenMessageWindow)
            {
                hiddenMessageWindow.PowerModeMayHaveChanged -= OnPowerModeMayHaveChanged;
            }
            uiCommandService.Dispose();
            updateCheckService.Dispose();
            blackoutService.Dispose();
            idleWatchService.Dispose();
            powerKeepAliveService.Dispose();
            screenSaverGuardService.Dispose();
            brightnessService.Dispose();
            inputHookService.Dispose();
            trayIconManager.Dispose();
            messageWindow.Dispose();
            log.Info("DimToOff stopped");
        }

        base.Dispose(disposing);
    }

    private sealed class HiddenMessageWindow : Form
    {
        private static readonly Guid[] PowerSettingGuids =
        [
            new("5D3E9A59-E9D5-4B00-A6BD-FF34FF516548"), // AC/DC power source
            new("245D8541-3943-4422-B025-13A784F679B7"), // active power scheme personality
            new("E00958C0-C213-4ACE-AC77-FECCED2EEEA5")  // battery saver / power saving status
        ];

        private readonly LogService log;
        private readonly List<nint> powerNotificationHandles = [];
        private PowrProf.EffectivePowerModeCallback? effectivePowerModeCallback;
        private nint effectivePowerModeNotificationHandle;
        private int? lastEffectivePowerMode;

        public event EventHandler? PowerModeMayHaveChanged;

        public HiddenMessageWindow(LogService log)
        {
            this.log = log;
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(1, 1);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RegisterPowerNotifications();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            UnregisterPowerNotifications();
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeConstants.WM_POWERBROADCAST &&
                (m.WParam.ToInt32() == NativeConstants.PBT_POWERSETTINGCHANGE ||
                 m.WParam.ToInt32() == NativeConstants.PBT_APMPOWERSTATUSCHANGE ||
                 m.WParam.ToInt32() == NativeConstants.PBT_APMRESUMEAUTOMATIC))
            {
                RaisePowerModeMayHaveChanged();
            }

            base.WndProc(ref m);
        }

        protected override void SetVisibleCore(bool value)
        {
            base.SetVisibleCore(false);
        }

        private void RegisterPowerNotifications()
        {
            foreach (Guid powerSettingGuid in PowerSettingGuids)
            {
                Guid guid = powerSettingGuid;
                nint handle = User32.RegisterPowerSettingNotification(
                    Handle,
                    ref guid,
                    NativeConstants.DEVICE_NOTIFY_WINDOW_HANDLE);

                if (handle == 0)
                {
                    log.Error($"Failed to register power setting notification: {powerSettingGuid}");
                    continue;
                }

                powerNotificationHandles.Add(handle);
            }

            RegisterEffectivePowerModeNotification();
        }

        private void UnregisterPowerNotifications()
        {
            UnregisterEffectivePowerModeNotification();

            foreach (nint handle in powerNotificationHandles)
            {
                User32.UnregisterPowerSettingNotification(handle);
            }

            powerNotificationHandles.Clear();
        }

        private void RegisterEffectivePowerModeNotification()
        {
            effectivePowerModeCallback = OnEffectivePowerModeChanged;

            try
            {
                int result = PowrProf.PowerRegisterForEffectivePowerModeNotifications(
                    NativeConstants.EFFECTIVE_POWER_MODE_V2,
                    effectivePowerModeCallback,
                    0,
                    out effectivePowerModeNotificationHandle);

                if (result != 0)
                {
                    effectivePowerModeNotificationHandle = 0;
                    effectivePowerModeCallback = null;
                    log.Info($"Effective power mode notifications unavailable. Win32 error={result}");
                }
            }
            catch (EntryPointNotFoundException)
            {
                effectivePowerModeCallback = null;
                log.Info("Effective power mode notifications are unavailable on this Windows version");
            }
            catch (DllNotFoundException ex)
            {
                effectivePowerModeCallback = null;
                log.Error("Effective power mode notifications could not be registered", ex);
            }
        }

        private void UnregisterEffectivePowerModeNotification()
        {
            if (effectivePowerModeNotificationHandle != 0)
            {
                PowrProf.PowerUnregisterFromEffectivePowerModeNotifications(effectivePowerModeNotificationHandle);
                effectivePowerModeNotificationHandle = 0;
            }

            effectivePowerModeCallback = null;
            lastEffectivePowerMode = null;
        }

        private void OnEffectivePowerModeChanged(int mode, nint context)
        {
            int? previous = lastEffectivePowerMode;
            lastEffectivePowerMode = mode;

            if (!previous.HasValue || previous.Value == mode)
            {
                return;
            }

            RaisePowerModeMayHaveChanged();
        }

        private void RaisePowerModeMayHaveChanged()
        {
            if (!IsHandleCreated)
            {
                return;
            }

            try
            {
                BeginInvoke((MethodInvoker)(() => PowerModeMayHaveChanged?.Invoke(this, EventArgs.Empty)));
            }
            catch (InvalidOperationException)
            {
            }
        }
    }
}
