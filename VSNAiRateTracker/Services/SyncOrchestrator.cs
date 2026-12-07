using System;
using System.Threading;
using System.Threading.Tasks;
using VSNAiRateTracker.Models;

namespace VSNAiRateTracker.Services;

public class SyncOrchestrator : ISyncOrchestrator
{
    private readonly ISecureStorageService _storageService;
    private readonly IAnthropicApiService _apiService;
    private readonly IBurnDownCalculator _calculator;
    private readonly ITrayIconManager _trayManager;
    private readonly IAnthropicAuthService _authService;
    private readonly ITelemetryService? _telemetryService;
    private readonly IClaudeCodeStatsService? _claudeCodeStatsService;
    private readonly Action? _openSettingsAction;
    private readonly Action? _shutdownAction;

    private readonly CancellationTokenSource _cts = new();
    private Task? _backgroundTask;
    private bool _isDisposed;

    public SyncOrchestrator(
        ISecureStorageService storageService,
        IAnthropicApiService apiService,
        IBurnDownCalculator calculator,
        ITrayIconManager trayManager,
        IAnthropicAuthService authService,
        Action? openSettingsAction = null,
        Action? shutdownAction = null,
        ITelemetryService? telemetryService = null,
        IClaudeCodeStatsService? claudeCodeStatsService = null)
    {
        _storageService = storageService ?? throw new ArgumentNullException(nameof(storageService));
        _apiService = apiService ?? throw new ArgumentNullException(nameof(apiService));
        _calculator = calculator ?? throw new ArgumentNullException(nameof(calculator));
        _trayManager = trayManager ?? throw new ArgumentNullException(nameof(trayManager));
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _openSettingsAction = openSettingsAction;
        _shutdownAction = shutdownAction;
        _telemetryService = telemetryService;
        _claudeCodeStatsService = claudeCodeStatsService;
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _trayManager.Initialize(
            onOpenSettings: OpenSettings,
            onRefreshNow: () => SyncOnceAsync(_cts.Token),
            onExit: Shutdown);

        _backgroundTask = Task.Run(async () =>
        {
            // Initial immediate synchronization
            await SyncOnceAsync(_cts.Token);

            while (!_cts.Token.IsCancellationRequested)
            {
                var config = await _storageService.LoadConfigAsync(_cts.Token);
                var minutes = config.SyncIntervalMinutes > 0 ? config.SyncIntervalMinutes : 5;
                var interval = TimeSpan.FromMinutes(minutes);

                using var timer = new PeriodicTimer(interval);
                try
                {
                    if (await timer.WaitForNextTickAsync(_cts.Token))
                    {
                        await SyncOnceAsync(_cts.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, _cts.Token);

        return Task.CompletedTask;
    }

    public async Task SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var config = await _storageService.LoadConfigAsync(cancellationToken);
            if (config.Telemetry != null && config.Telemetry.Enabled)
            {
                _telemetryService?.Initialize(config.Telemetry);
            }

            using var cycleSpan = _telemetryService?.StartActivity("SyncCycle");

            if (!config.HasCredentials)
            {
                _trayManager.SetAlert("VSNAiRateTracker - Inicia sesión con Anthropic o configura una API Key", isCritical: false);
                _telemetryService?.LogWarning("Sincronización omitida: sin credenciales configuradas.");
                _telemetryService?.ForceFlush();
                return;
            }

            // Proactively refresh OAuth token if it's nearing expiration
            if (config.AuthTokens != null && config.AuthTokens.IsExpired(TimeSpan.FromMinutes(5)))
            {
                using var refreshSpan = _telemetryService?.StartActivity("RefreshToken");
                
                // First try: refresh token via OAuth endpoint
                var refreshedTokens = await _authService.RefreshTokensAsync(config.AuthTokens, cancellationToken);
                
                // Second try: check if Claude CLI credentials on disk are updated
                if (refreshedTokens == null || refreshedTokens.IsExpired())
                {
                    refreshedTokens = await _authService.TryImportFromClaudeCliAsync(cancellationToken);
                }

                if (refreshedTokens != null && !refreshedTokens.IsExpired())
                {
                    config.AuthTokens = refreshedTokens;
                    await _storageService.SaveConfigAsync(config, cancellationToken);
                }
                else
                {
                    _trayManager.SetAlert("VSNAiRateTracker - Sesión de Anthropic expirada. Abre un terminal e inicia sesión con 'claude auth login'.", isCritical: true);
                    _telemetryService?.LogWarning("Sesión de Anthropic expirada; no se pudo refrescar.");
                    _telemetryService?.ForceFlush();
                    return;
                }
            }

            AnthropicUsageResult result;
            var apiSw = System.Diagnostics.Stopwatch.StartNew();
            using (var apiSpan = _telemetryService?.StartActivity("GetUsageApi"))
            {
                result = await _apiService.GetUsageAsync(config.ApiKey, config.AuthTokens, cancellationToken);
                apiSw.Stop();
                apiSpan?.SetTag("http.status_code", result.StatusCode);
                apiSpan?.SetTag("usage.success", result.IsSuccess);
            }
            _telemetryService?.RecordApiCall(result.StatusCode != 0 ? result.StatusCode : (result.IsSuccess ? 200 : 500), result.IsSuccess, apiSw.ElapsedMilliseconds);

            if (!result.IsSuccess)
            {
                if (result.IsSessionExpired)
                {
                    // Attempt token refresh on 401
                    if (config.AuthTokens != null)
                    {
                        var refreshedTokens = await _authService.RefreshTokensAsync(config.AuthTokens, cancellationToken);
                        if (refreshedTokens == null || refreshedTokens.IsExpired())
                        {
                            refreshedTokens = await _authService.TryImportFromClaudeCliAsync(cancellationToken);
                        }

                        if (refreshedTokens != null && !refreshedTokens.IsExpired())
                        {
                            config.AuthTokens = refreshedTokens;
                            await _storageService.SaveConfigAsync(config, cancellationToken);
                            result = await _apiService.GetUsageAsync(config.ApiKey, config.AuthTokens, cancellationToken);
                        }
                    }

                    if (!result.IsSuccess)
                    {
                        _trayManager.SetAlert("VSNAiRateTracker - Sesión de Anthropic expirada. Abre un terminal e inicia sesión con 'claude auth login'.", isCritical: true);
                        _telemetryService?.LogError($"Sesión expirada tras intento de refresco: {result.ErrorMessage}");
                        _telemetryService?.ForceFlush();
                        return;
                    }
                }
                else
                {
                    _trayManager.SetAlert($"Error consultando Anthropic: {result.ErrorMessage}", isCritical: false);
                    _telemetryService?.LogError($"Error consultando Anthropic: {result.ErrorMessage}");
                    _telemetryService?.ForceFlush();
                    return;
                }
            }

            var usageState = _calculator.Calculate(
                config.Schedule,
                result.PercentConsumed,
                result.CycleStart,
                result.CycleEnd,
                DateTimeOffset.UtcNow,
                config.Thresholds);

            usageState.FiveHourUtilization = result.FiveHourUtilization;
            usageState.FiveHourResetsAt    = result.FiveHourResetsAt;

            sw.Stop();
            _telemetryService?.RecordUsageSync(result, usageState, sw.ElapsedMilliseconds);
            await PublishClaudeCodeStatsAsync(cancellationToken);
            
            var fiveHourInfo = result.FiveHourUtilization.HasValue ? $", 5h: {result.FiveHourUtilization.Value:F0}%" : string.Empty;
            _telemetryService?.LogInfo($"Sincronización completada: Semanal {result.PercentConsumed:F0}% (desfase {usageState.DeltaHours:F1}h, {usageState.StatusDescription}){fiveHourInfo}");

            cycleSpan?.SetTag("vsn.delta_hours", usageState.DeltaHours);
            cycleSpan?.SetTag("vsn.status", usageState.Status.ToString());
            cycleSpan?.SetTag("anthropic.percent_consumed", result.PercentConsumed);
            if (result.SevenDayUtilization.HasValue)
            {
                cycleSpan?.SetTag("anthropic.seven_day_percent", result.SevenDayUtilization.Value);
            }
            if (result.FiveHourUtilization.HasValue)
            {
                cycleSpan?.SetTag("anthropic.five_hour_percent", result.FiveHourUtilization.Value);
            }

            _trayManager.UpdateState(usageState);
            _telemetryService?.ForceFlush();
        }
        catch (OperationCanceledException)
        {
            // Graceful cancellation
        }
        catch (Exception ex)
        {
            _telemetryService?.LogError($"Error inesperado durante la sincronización: {ex.Message}", ex);
            _trayManager.SetAlert($"Error inesperado: {ex.Message}", isCritical: true);
            _telemetryService?.ForceFlush();
        }
    }

    /// <summary>
    /// Publishes local Claude Code activity (tokens per model, sessions, context occupancy) alongside the account metrics.
    /// Only runs when telemetry is enabled; a failure here never affects the tray status.
    /// </summary>
    private async Task PublishClaudeCodeStatsAsync(CancellationToken cancellationToken)
    {
        if (_claudeCodeStatsService == null || _telemetryService == null || !_telemetryService.IsEnabled)
        {
            return;
        }

        try
        {
            var stats = await _claudeCodeStatsService.GetTodayStatsAsync(cancellationToken);
            if (stats != null)
            {
                _telemetryService.RecordClaudeCodeStats(stats);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _telemetryService.LogWarning($"No se pudieron leer las estadísticas locales de Claude Code: {ex.Message}");
        }
    }

    public void OpenSettings()
    {
        _openSettingsAction?.Invoke();
    }

    public void Shutdown()
    {
        if (_isDisposed)
            return;

        _cts.Cancel();
        _trayManager.Dispose();
        _shutdownAction?.Invoke();
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _cts.Cancel();
        _cts.Dispose();
        _trayManager.Dispose();
    }
}
