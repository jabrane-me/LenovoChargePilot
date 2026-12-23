using System.ComponentModel;
using System.Globalization;
using ChargePilot.Core;

namespace ChargePilot.App;

public sealed record HealthPipelineItem(
    string Label,
    string StatusText,
    SemanticTone Tone,
    string Detail);

public sealed record ActivityTimelineItem(
    string TimeText,
    string KindLabel,
    string Summary,
    string MetaText,
    SemanticTone Tone);

public sealed class DiagnosticsViewModel : ObservableObject
{
    private readonly MainViewModel mainViewModel;
    private bool technicalDetailsExpanded;
    private bool copiedFeedbackVisible;

    public DiagnosticsViewModel(MainViewModel mainViewModel)
    {
        this.mainViewModel = mainViewModel;
        mainViewModel.PropertyChanged += MainViewModel_PropertyChanged;
    }

    public MainViewModel Main => mainViewModel;

    public bool TechnicalDetailsExpanded
    {
        get => technicalDetailsExpanded;
        set => SetProperty(ref technicalDetailsExpanded, value);
    }

    public bool CopiedFeedbackVisible
    {
        get => copiedFeedbackVisible;
        private set
        {
            if (SetProperty(ref copiedFeedbackVisible, value))
            {
                OnPropertyChanged(nameof(CopyButtonText));
            }
        }
    }

    public string CopyButtonText => CopiedFeedbackVisible ? "Copied \u2713" : "Copy status";

    public IReadOnlyList<HealthPipelineItem> HealthPipeline => BuildHealthPipeline();
    public IReadOnlyList<ActivityTimelineItem> ActivityTimeline => BuildActivityTimeline();
    public bool HasActivity => ActivityTimeline.Count > 0;

    public string ProtocolAndSessionText => mainViewModel.Status is AgentStatusSnapshot s
        ? $"Protocol v{s.ProtocolVersion} \u00B7 Rev {s.SettingsRevision} \u00B7 Session {ShortId(s.CurrentSessionIdentifier)}"
        : "No active session";

    public string GuardianStateText => mainViewModel.Status is AgentStatusSnapshot s
        ? StatusFormatter.SplitWords(s.GuardianState.ToString())
        : "Unavailable";

    public string HoldDetailText => mainViewModel.Status is AgentStatusSnapshot s
        ? !string.IsNullOrWhiteSpace(s.HoldReason)
            ? s.HoldReason!
            : s.TargetHoldActive
                ? $"Hold active · resume \u2264{StatusFormatter.FormatPercent(s.ResumeBelowPercentage ?? s.ResumeTrigger)}"
                : "No active target hold"
        : "Unavailable";

    public string LastRestoreText => mainViewModel.Status?.LastSuccessfulConservationRestorationUtc is DateTimeOffset restored
        ? $"{restored.ToLocalTime():HH:mm:ss} ({StatusFormatter.FormatAge(restored)})"
        : "None recorded";

    public string SleepLockText => mainViewModel.Status is AgentStatusSnapshot s
        ? !string.IsNullOrWhiteSpace(s.SleepInhibitionError)
            ? $"Error: {s.SleepInhibitionError}"
            : s.SleepInhibitionActive
                ? (s.ModernStandbyDetected ? "Active (Modern Standby)" : "Active (System Required)")
                : (s.ModernStandbyDetected ? "Inactive \u00B7 Modern Standby (S0ix) detected" : "Inactive \u00B7 S3 sleep")
        : "Unknown";

    public string TelemetrySummaryText => BuildTelemetrySummary();
    public string TelemetryDetailText => BuildTelemetryDetail();
    public bool HasTelemetryDetails => mainViewModel.Status?.Telemetry is not null;

    public string UserDataFolderPath => System.IO.Path.GetDirectoryName(mainViewModel.PreferencesStore.Path) ?? string.Empty;

    public async Task NotifyCopiedAsync()
    {
        CopiedFeedbackVisible = true;
        await Task.Delay(2000);
        CopiedFeedbackVisible = false;
    }

    public void Detach()
    {
        mainViewModel.PropertyChanged -= MainViewModel_PropertyChanged;
    }

    private void MainViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(string.Empty);
    }

    private IReadOnlyList<HealthPipelineItem> BuildHealthPipeline()
    {
        AgentStatusSnapshot? s = mainViewModel.Status;
        bool connected = mainViewModel.IsConnected && s is not null;

        var ipc = connected
            ? new HealthPipelineItem("IPC Pipe", "Connected", SemanticTone.Success, mainViewModel.ConnectionDetail)
            : new HealthPipelineItem("IPC Pipe", "Offline", SemanticTone.Warning, mainViewModel.ConnectionDetail);

        var heartbeat = s is null
            ? new HealthPipelineItem("Heartbeat", "None", SemanticTone.Warning, "Waiting for Agent heartbeat.")
            : new HealthPipelineItem("Heartbeat", StatusFormatter.FormatAge(s.HeartbeatTimestampUtc), SemanticTone.Success, $"Last heartbeat at {s.HeartbeatTimestampUtc.ToLocalTime():HH:mm:ss}.");

        var backend = s is null
            ? new HealthPipelineItem("Backend", "Unknown", SemanticTone.Warning, "No backend observation.")
            : s.BackendAvailable
                ? new HealthPipelineItem("Backend", "Ready", SemanticTone.Success, s.Backend)
                : new HealthPipelineItem("Backend", "Unavailable", SemanticTone.Danger, s.Backend);

        var mode = s?.LastVerifiedMode is ChargingMode verified
            ? new HealthPipelineItem("Mode", verified.DisplayName(), StatusFormatter.ResolveModeTone(verified), $"Raw {s.LastVerifiedRawMode}")
            : new HealthPipelineItem("Mode", "Unverified", s?.StateIsFault() == true ? SemanticTone.Danger : SemanticTone.Warning, "No direct native read-back.");

        var startup = new HealthPipelineItem(
            "Startup",
            mainViewModel.StartupHealthTitle,
            mainViewModel.StartupHealthTone,
            mainViewModel.StartupHealthDetail);

        return new[] { ipc, heartbeat, backend, mode, startup };
    }

    private IReadOnlyList<ActivityTimelineItem> BuildActivityTimeline()
    {
        IReadOnlyList<GuardianActivityEntry> entries = mainViewModel.RecentActivity;
        if (entries.Count == 0)
        {
            return Array.Empty<ActivityTimelineItem>();
        }

        return entries
            .OrderByDescending(static e => e.TimestampUtc)
            .Take(15)
            .Select(static entry =>
            {
                var metaParts = new List<string>(3);
                if (entry.BatteryPercentage is int pct)
                {
                    metaParts.Add($"{pct}%");
                }

                if (entry.ObservedMode is ChargingMode observed)
                {
                    metaParts.Add(observed.DisplayName());
                }

                if (entry.State is GuardianState state)
                {
                    metaParts.Add(StatusFormatter.SplitWords(state.ToString()));
                }

                SemanticTone tone = entry.Succeeded == false
                    ? SemanticTone.Danger
                    : entry.ObservedMode == ChargingMode.Conservation
                        ? SemanticTone.Success
                        : entry.ObservedMode == ChargingMode.Rapid
                            ? SemanticTone.Rapid
                            : SemanticTone.Accent;

                return new ActivityTimelineItem(
                    entry.TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    entry.Kind.ToUpperInvariant(),
                    entry.Summary,
                    string.Join(StatusFormatter.Separator, metaParts),
                    tone);
            })
            .ToArray();
    }

    private string BuildTelemetrySummary()
    {
        BatteryTelemetry? t = mainViewModel.Status?.Telemetry;
        if (t is null)
        {
            return "Hardware telemetry unavailable";
        }

        var parts = new List<string>(4);
        if (t.ChargeRateMilliwatts is int rateMw)
        {
            double watts = rateMw / 1000.0;
            string sign = watts > 0 ? "+" : watts < 0 ? "\u2212" : string.Empty;
            parts.Add(string.Format(CultureInfo.InvariantCulture, "{0}{1:0.0} W", sign, Math.Abs(watts)));
        }

        if (t.VoltageMillivolts is int mv && mv > 0)
        {
            parts.Add(string.Format(CultureInfo.InvariantCulture, "{0:0.00} V", mv / 1000.0));
        }

        if (t.TemperatureCelsius is double temp)
        {
            parts.Add(string.Format(CultureInfo.InvariantCulture, "{0:0.0}\u00B0C", temp));
        }

        if (t.BatteryHealthPercentage is double health)
        {
            parts.Add(string.Format(CultureInfo.InvariantCulture, "{0:0.#}% health", health));
        }

        return parts.Count > 0 ? string.Join(StatusFormatter.Separator, parts) : "Basic percentage & AC telemetry only";
    }

    private string BuildTelemetryDetail()
    {
        BatteryTelemetry? t = mainViewModel.Status?.Telemetry;
        if (t is null)
        {
            return "No extended battery query data received from Agent.";
        }

        var parts = new List<string>(4);
        if (t.RemainingCapacityMilliwattHours is int rem && t.FullChargeCapacityMilliwattHours is int full && full > 0)
        {
            parts.Add(string.Format(CultureInfo.InvariantCulture, "Charge {0:0.0} / {1:0.0} Wh", rem / 1000.0, full / 1000.0));
        }

        if (t.DesignCapacityMilliwattHours is int design && design > 0)
        {
            parts.Add(string.Format(CultureInfo.InvariantCulture, "Design {0:0.0} Wh", design / 1000.0));
        }

        if (t.CycleCount is int cycles && cycles >= 0)
        {
            parts.Add(string.Format(CultureInfo.InvariantCulture, "{0} cycles", cycles));
        }

        if (t.EstimatedTimeToTargetSeconds is int etaTarget && etaTarget > 0)
        {
            parts.Add($"~{StatusFormatter.FormatDurationShort(etaTarget)} to target");
        }
        else if (t.EstimatedTimeRemainingSeconds is int etaRem && etaRem > 0)
        {
            parts.Add($"~{StatusFormatter.FormatDurationShort(etaRem)} remaining");
        }

        return parts.Count > 0 ? string.Join(StatusFormatter.Separator, parts) : $"Source: {t.Source}";
    }

    private static string ShortId(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? StatusFormatter.EmDash
            : id.Length > 10 ? id[..10] : id;
}
