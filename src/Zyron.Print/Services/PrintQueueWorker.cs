using System.Diagnostics;
using System.Security;
using Zyron.Print.Configuration;
using Zyron.Print.Infrastructure;
using Zyron.Print.Models;
using Zyron.Print.Printing;

namespace Zyron.Print.Services;

public interface IWorkerClock
{
    TimeSpan Elapsed { get; }
    Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken);
}

internal sealed class WorkerClock : IWorkerClock
{
    private readonly Stopwatch _timer = Stopwatch.StartNew();
    public TimeSpan Elapsed => _timer.Elapsed;
    public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken) =>
        Task.Delay(duration, cancellationToken);
}

public sealed class PrintQueueWorker : IDisposable
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(60);
    private readonly SettingsStore _settings;
    private readonly CredentialStore _credentials;
    private readonly SupabaseDeviceClient _api;
    private readonly IReceiptPrinter _printer;
    private readonly IWorkerClock _clock;
    private readonly FileLogger _logger;
    private CancellationTokenSource? _cancellation;
    private Task? _loop;

    public PrintQueueWorker(
        SettingsStore settings,
        CredentialStore credentials,
        SupabaseDeviceClient api,
        IReceiptPrinter printer,
        FileLogger logger,
        IWorkerClock? clock = null)
    {
        _settings = settings;
        _credentials = credentials;
        _api = api;
        _printer = printer;
        _logger = logger;
        _clock = clock ?? new WorkerClock();
    }

    public event EventHandler<WorkerStatus>? StatusChanged;

    public void Start()
    {
        if (_loop is { IsCompleted: false }) return;
        _cancellation = new CancellationTokenSource();
        _loop = RunAsync(_cancellation.Token);
    }

    public async Task StopAsync()
    {
        if (_cancellation is null) return;
        _cancellation.Cancel();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { }
        }
        _cancellation.Dispose();
        _cancellation = null;
    }

    private sealed record Session(PairingId Pairing, string Url, string Key, string Printer);

    private Session? CurrentSession(AppSettings settings)
    {
        var credential = _credentials.Load();
        if (credential is null || credential.DeviceId == Guid.Empty || credential.RestaurantId == Guid.Empty
            || string.IsNullOrWhiteSpace(credential.AccessToken) || !_api.IsConfigured)
            return null;

        return new Session(credential.Pairing, settings.SupabaseUrl, settings.SupabaseAnonKey, settings.PrinterName);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        Session? session = null;
        bool? storeOpen = null;
        var nextHeartbeatAt = TimeSpan.Zero;

        while (!cancellationToken.IsCancellationRequested)
        {
            var settings = _settings.Current;
            var delay = TimeSpan.FromSeconds(Math.Clamp(settings.PollIntervalSeconds,
                AppSettings.MinimumPollIntervalSeconds, AppSettings.MaximumPollIntervalSeconds));
            try
            {
                var current = CurrentSession(settings);
                if (session != current)
                {
                    session = current;
                    storeOpen = null;
                    nextHeartbeatAt = TimeSpan.Zero;
                }
                if (session is null || string.IsNullOrWhiteSpace(settings.PrinterName))
                {
                    if (session is null)
                        Publish(ConnectionState.Disconnected, "Aguardando pareamento");
                    else
                        Publish(ConnectionState.Error, "Selecione uma impressora");
                    await _clock.DelayAsync(delay, cancellationToken);
                    continue;
                }

                if (_clock.Elapsed >= nextHeartbeatAt)
                {
                    storeOpen = null;
                    try
                    {
                        storeOpen = await _api.HeartbeatAsync(settings.PrinterName, "connected", cancellationToken);
                    }
                    finally
                    {
                        nextHeartbeatAt = _clock.Elapsed + HeartbeatInterval;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    if (session != CurrentSession(_settings.Current))
                    {
                        session = null;
                        continue;
                    }
                }

                if (storeOpen == true)
                {
                    Publish(ConnectionState.Connected, "Conectado e aguardando pedidos");
                    cancellationToken.ThrowIfCancellationRequested();
                    var job = await _api.ClaimNextAsync(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (job is not null)
                    {
                        if (session != CurrentSession(_settings.Current))
                        {
                            session = null;
                            continue;
                        }
                        await ProcessAsync(job, settings, session.Pairing, cancellationToken);
                        continue;
                    }
                }
                else if (storeOpen == false)
                    Publish(ConnectionState.Connected, "Loja fechada; fila de impressão pausada");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                storeOpen = null;
                _logger.Error("Falha ao consultar a fila.", exception);
                Publish(ConnectionState.Error, exception.Message);
            }

            var remaining = nextHeartbeatAt - _clock.Elapsed;
            if (remaining > TimeSpan.Zero && remaining < delay) delay = remaining;
            await _clock.DelayAsync(delay, cancellationToken);
        }
    }

    private async Task ProcessAsync(PrintJob job, AppSettings settings, PairingId pairing, CancellationToken cancellationToken)
    {
        if (job.RestaurantId != pairing.RestaurantId)
        {
            _logger.Error($"Bloqueado trabalho {job.Id} de outra loja.");
            throw new SecurityException("O servidor retornou um trabalho de outra loja.");
        }

        try
        {
            Publish(ConnectionState.Printing, job.IsReprint ? "Reimprimindo comanda" : "Imprimindo comanda");
            var bytes = EscPosReceiptBuilder.BuildFromPayload(job.ReceiptPayload, job.PaperWidth, job.Cut && settings.CutPaper);
            for (var copy = 1; copy <= Math.Clamp(job.Copies, 1, 5); copy++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _printer.Print(settings.PrinterName, bytes, $"ZYRON - {job.Id} - via {copy}");
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Error($"Falha no trabalho {job.Id}.", exception);
            try
            {
                await _api.FailAsync(job.Id, exception.Message, 30, cancellationToken);
            }
            catch (Exception reportException)
            {
                _logger.Error($"Não foi possível registrar a falha do trabalho {job.Id}.", reportException);
            }
            throw new InvalidOperationException("Falha na impressão da comanda.", exception);
        }

        // A perda da confirmação não é uma falha de impressão. Não solicitar outra via.
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await _api.CompleteAsync(job.Id, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Error($"Falha ao confirmar o trabalho {job.Id}.", exception);
            throw new InvalidOperationException("Comanda enviada à impressora, mas sem confirmação do servidor.", exception);
        }
        Publish(ConnectionState.Connected, "Impressão concluída");
    }

    private void Publish(ConnectionState state, string message) =>
        StatusChanged?.Invoke(this, new WorkerStatus(state, message));

    public void Dispose()
    {
        _cancellation?.Cancel();
        _cancellation?.Dispose();
    }
}
