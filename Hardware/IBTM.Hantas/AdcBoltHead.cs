using System;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using IBTM.Core;
using IBTM.Device;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace IBTM.Hantas;

public sealed class AdcBoltHead : IBoltHead
{
    private readonly IAdcBus _bus;
    private readonly IIoService _io;
    private readonly OutputIo _start;
    private readonly OutputIo _direction;
    private readonly OutputIo _reset;
    private readonly OutputIo[] _presetBits;
    private const int ResetPulseMilliseconds = 100;
    private const int PreStartDelayMilliseconds = 100;
    private const ushort ForwardRunTimeout = 300;
    private readonly HantasSettings _connection;
    private readonly byte _slaveAddress;
    private readonly ILogger<AdcBoltHead> _logger;
    // Connection edits apply to a newly created head, together with its slave address.
    private readonly string _portName;
    private readonly int _baudRate;
    // Requested preset; never a substitute for controller feedback.
    private ushort? _requestedPreset;

    public AdcBoltHead(
        [FromKeyedServices] IAdcBus bus,
        IIoService io,
        [ServiceKey] FasteningHead head,
        HantasSettings connection,
        byte? slaveAddress = null,
        string? portName = null,
        int? baudRate = null,
        ILogger<AdcBoltHead>? logger = null)
    {
        _bus = bus;
        _io = io;
        (_start, _direction, _reset) = head switch
        {
            FasteningHead.Pickup => (OutputIo.PickupBoltStart, OutputIo.PickupBoltDirection, OutputIo.PickupBoltReset),
            FasteningHead.Shooting => (OutputIo.ShootingBoltStart, OutputIo.ShootingBoltDirection, OutputIo.ShootingBoltReset),
            _ => throw new ArgumentOutOfRangeException(nameof(head)),
        };
        _presetBits = head == FasteningHead.Pickup
            ? [OutputIo.PickupBoltPreset1, OutputIo.PickupBoltPreset2, OutputIo.PickupBoltPreset3]
            : [OutputIo.ShootingBoltPreset1, OutputIo.ShootingBoltPreset2, OutputIo.ShootingBoltPreset3];
        _connection = connection;
        _slaveAddress = slaveAddress ?? (head == FasteningHead.Pickup
            ? connection.PickupSlaveAddress : connection.ShootingSlaveAddress);
        _portName = portName ?? (head == FasteningHead.Pickup
            ? connection.PickupPortName : connection.ShootingPortName);
        _baudRate = baudRate ?? (head == FasteningHead.Pickup
            ? connection.PickupBaudRate : connection.ShootingBaudRate);
        _logger = logger ?? NullLogger<AdcBoltHead>.Instance;
    }

    public AdcStatusMonitor Monitor => _bus.Monitor;

    private async Task StartMonitorAsync(CancellationToken cancellationToken)
    {
        _bus.Open(_portName, _baudRate, _slaveAddress);
        Monitor.IntervalMilliseconds = _connection.StatusPollMilliseconds;
        await Monitor.StartAsync(_slaveAddress, cancellationToken);
    }

    public async Task CheckReadyAsync(CancellationToken cancellationToken = default, bool waitForStop = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _io.CheckReady();
        RequireReady(await WaitForStatusAsync(cancellationToken, waitForStop: waitForStop));
    }

    private void RequireReady(AdcControllerStatus status)
    {
        if (status.Alarm != 0 || !status.Ready || status.Running || _io.GetOutput(_start))
            throw new InvalidOperationException(
                UiText.Format($"ADC {_portName}/{_slaveAddress} not ready: {AdcControllerError.Describe(status.Alarm)}, READY={status.Ready}, RUN={status.Running}, START={_io.GetOutput(_start)}."));
    }

    private async Task<AdcControllerStatus> WaitForStatusAsync(
        CancellationToken cancellationToken, ushort? expectedPreset = null, bool waitForStop = false)
    {
        var responseTimeoutMilliseconds = _connection.ResponseTimeoutMilliseconds;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(responseTimeoutMilliseconds);
        // Wait for the shared acquisition loop, never issue a second status query here.
        var after = Stopwatch.GetTimestamp();
        await StartMonitorAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(
            (long)responseTimeoutMilliseconds * _connection.ReadAttempts + Monitor.IntervalMilliseconds));
        var waitingForReady = false;
        try
        {
            var status = await Monitor.WaitForSampleAsync(after, timeout.Token);
            while (waitForStop && !_io.GetOutput(_start)
                && (status.Alarm == 0 && (status.Running || !status.Ready)
                    || status.Alarm == ForwardRunTimeout && status.Running))
                status = await Monitor.WaitForSampleAsync(Stopwatch.GetTimestamp(), timeout.Token);
            while (expectedPreset is { } preset && status is { Alarm: 0, Running: false }
                && (!status.Ready || status.Preset != preset)
                && !_io.GetOutput(_start))
            {
                if (!waitingForReady)
                    _logger.LogInformation(
                        "ADC {Port}/{Slave}: waiting for preset/READY; requested preset={RequestedPreset}, actual preset={ActualPreset}, READY={Ready}; START remains OFF.",
                        _portName, _slaveAddress, preset, status.Preset, status.Ready);
                waitingForReady = true;
                // READY may still describe the previous preset during an I/O changeover.
                // Require matching live feedback within the same overall deadline.
                status = await Monitor.WaitForSampleAsync(Stopwatch.GetTimestamp(), timeout.Token);
            }
            if (expectedPreset is not null)
                _logger.LogInformation("ADC {Port}/{Slave}: preset readiness checked; requested preset={RequestedPreset}, actual preset={ActualPreset}, READY={Ready}, RUN={Running}, ALARM={Alarm}, elapsed={ElapsedMs:F1} ms.",
                    _portName, _slaveAddress, expectedPreset, status.Preset, status.Ready, status.Running, status.Alarm,
                    Stopwatch.GetElapsedTime(after).TotalMilliseconds);
            return status;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (waitForStop)
                throw new TimeoutException(
                    UiText.Format($"ADC {_portName}/{_slaveAddress}: motor stop timeout; RUN={Monitor.Sample?.Status?.Running}, READY={Monitor.Sample?.Status?.Ready}."));
            if (waitingForReady)
                throw new TimeoutException(
                    UiText.Format($"ADC {_portName}/{_slaveAddress}: READY timeout after preset selection; requested preset={expectedPreset}, actual preset={Monitor.Sample?.Status?.Preset}, READY={Monitor.Sample?.Status?.Ready}; last rejection={Monitor.Sample?.Rejection ?? UiText.Get("None")}."));
            throw new TimeoutException(
                UiText.Format($"ADC {_portName}/{_slaveAddress}: no fresh controller status from the monitor; last rejection={Monitor.Sample?.Rejection ?? UiText.Get("None")}."));
        }
    }

    // ADC Preset Select 1, 2 and 3 have binary weights 1, 2 and 4.
    private int PresetOutputValue
    {
        get
        {
            var value = 0;
            for (var bit = 0; bit < _presetBits.Length; bit++)
                if (_io.GetOutput(_presetBits[bit]))
                    value |= 1 << bit;
            return value;
        }
    }

    public async Task SelectPresetAsync(ushort preset, CancellationToken cancellationToken = default, bool resetOnAlarm = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (preset is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(preset), UiText.Get("IO bolt presets are 1, 2 and 3."));
        _io.CheckReady();
        if (_io.GetOutput(_start))
            throw new InvalidOperationException(UiText.Get("Turn START OFF before selecting a preset."));
        _requestedPreset = null;
        var presetSettleMilliseconds = _connection.PresetSettleMilliseconds;
        ArgumentOutOfRangeException.ThrowIfNegative(presetSettleMilliseconds);
        var current = PresetOutputValue;
        if (current != preset)
        {
            void SetPresetBits(int mask, bool on)
            {
                for (var bit = 0; bit < _presetBits.Length; bit++)
                    if ((mask & (1 << bit)) != 0)
                        _io.SetOutput(_presetBits[bit], on);
            }

            SetPresetBits(current & ~preset, false);
            SetPresetBits(preset & ~current, true);
            _logger.LogInformation("ADC {Port}/{Slave}: preset {Preset} settling for {DelayMs} ms; START remains OFF.",
                _portName, _slaveAddress, preset, presetSettleMilliseconds);
            await Task.Delay(presetSettleMilliseconds, cancellationToken);
        }
        // Matching outputs never replace fresh controller preset/READY feedback.
        var status = await WaitForStatusAsync(cancellationToken, expectedPreset: preset);
        if (resetOnAlarm && status.Alarm != 0)
        {
            _logger.LogWarning("ADC {Port}/{Slave} reports alarm {Alarm}; resetting once before the next bolt.",
                _portName, _slaveAddress, status.Alarm);
            await ResetAsync(cancellationToken);
            status = await WaitForStatusAsync(cancellationToken, expectedPreset: preset);
        }
        RequireReady(status);
        cancellationToken.ThrowIfCancellationRequested();
        _requestedPreset = preset;
    }

    public async Task<ushort> ReadTorqueCompensationAsync(ushort preset, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (preset is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(preset), UiText.Get("IO bolt presets are 1, 2 and 3."));
        _io.CheckReady();
        if (_io.GetOutput(_start))
            throw new InvalidOperationException(UiText.Get("Turn START OFF before reading preset settings."));
        await StartMonitorAsync(cancellationToken);
        // ADC presets occupy 15 holding registers; the last is torque compensation (%).
        var registers = await Monitor.EnqueueAsync(
            token => _bus.ReadRegistersAsync(_slaveAddress, AdcFunctionCode.ReadHoldingRegisters,
                (ushort)(preset * 15), 1, token), cancellationToken);
        _logger.LogInformation("ADC {Port}/{Slave}: preset {Preset} torque compensation={Compensation}% at operation start.",
            _portName, _slaveAddress, preset, registers[0]);
        return registers[0];
    }

    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _io.SetOutput(_start, false);
        cancellationToken.ThrowIfCancellationRequested();
        Exception? failure = null;
        try
        {
            _io.SetOutput(_reset, true);
            await Task.Delay(ResetPulseMilliseconds, cancellationToken);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        try
        {
            _io.SetOutput(_reset, false);
        }
        catch (Exception cleanupFailure) when (failure is not null)
        {
            throw new AggregateException(UiText.Get("ADC RESET and output release both failed."), failure, cleanupFailure);
        }
        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);

        cancellationToken.ThrowIfCancellationRequested();
        _io.CheckReady();
        await StartMonitorAsync(cancellationToken);
        await Monitor.EnqueueAsync(async token =>
        {
            const ushort address = (ushort)AdcRemoteRegister.AlarmReset;
            _logger.LogInformation("ADC {Port}/{Slave}: I/O RESET OFF, writing Modbus alarm reset {Address}=1.",
                _portName, _slaveAddress, address);
            await _bus.WriteRegisterAsync(_slaveAddress, address, 1, token);
            return true;
        }, cancellationToken);
        _logger.LogInformation("ADC {Port}/{Slave}: Modbus alarm reset acknowledged, checking READY and alarm.",
            _portName, _slaveAddress);
        await CheckReadyAsync(cancellationToken);
    }

    // Manual hold-to-run only. Cancellation stops rotation; it is not a loose-complete result.
    public async Task RunReverseAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _io.CheckReady();
        if (_io.GetOutput(_start))
            throw new InvalidOperationException(UiText.Get("Turn START OFF before loosening."));
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Exception? failure = null;
        Exception? ioFailure = null;
        void OnIoFaulted(Exception exception)
        {
            ioFailure = exception;
            OperationCancellation.CancelIfNotDisposed(operation);
        }
        _io.Faulted += OnIoFaulted;
        try
        {
            _io.SetOutput(_direction, true);
            await CheckReadyAsync(operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            _io.SetOutput(_start, true);
            await Task.Delay(Timeout.Infinite, operation.Token);
        }
        catch (OperationCanceledException) when (ioFailure is not null)
        {
            failure = ioFailure;
            throw ioFailure;
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            _io.Faulted -= OnIoFaulted;
            StopAfterOperation(failure);
        }
    }

    public async Task<BoltResult> TightenAsync(
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task>? feedAsync = null,
        int dryRunMilliseconds = 0,
        Action<BoltResult>? resultReceived = null,
        ushort? torqueCompensationPercent = null,
        bool stopFeedOnCompletion = true,
        Func<CancellationToken, Task>? approachAsync = null,
        BoltFasteningStage stage = BoltFasteningStage.Single)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(dryRunMilliseconds);
        var fasteningTimeoutMilliseconds = stage == BoltFasteningStage.Preliminary
            ? _connection.PickupPreliminaryTimeoutMilliseconds
            : _connection.FasteningTimeoutMilliseconds;
        var hasMotion = approachAsync is not null || feedAsync is not null;
        if (dryRunMilliseconds == 0 || hasMotion)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fasteningTimeoutMilliseconds);
        var operationTimeoutMilliseconds = fasteningTimeoutMilliseconds;
        if (dryRunMilliseconds > 0)
            operationTimeoutMilliseconds = hasMotion
                ? Math.Min(dryRunMilliseconds, fasteningTimeoutMilliseconds) : dryRunMilliseconds;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        (ushort EventCount, ushort Preset)? started = null;
        BoltResult? completed = null;
        AdcFasteningResult? lastResult = null;
        var runObserved = false;
        var startedAt = long.MaxValue;
        var preparationStartedAt = Stopwatch.GetTimestamp();
        long? eventQueuedAt = null;
        long? eventReadStartedAt = null;
        long? eventReceivedAt = null;
        var stopped = new TaskCompletionSource<AdcStatusSample>(TaskCreationOptions.RunContinuationsAsynchronously);
        var statusSamples = 0;
        var rejectedSamples = 0;
        var longestQueryMilliseconds = 0.0;
        long? lastRunningQueryAt = null;
        AdcStatusSample? finishedSample = null;
        DateTimeOffset? completionObservedAt = null;
        long? feedStopRequestedAt = null;
        long? resultQueuedAt = null;
        long? resultReceivedAt = null;
        Exception? failure = null;
        var fasteningTimedOut = false;
        Exception? ioFailure = null;
        void OnFaulted(Exception exception)
        {
            Interlocked.CompareExchange(ref ioFailure, exception, null);
            OperationCancellation.CancelIfNotDisposed(timeout);
        }
        void OnStatusSampled(AdcStatusSample sample)
        {
            var cycleStartedAt = Interlocked.Read(ref startedAt);
            if (sample.StartedAt < cycleStartedAt)
                return;
            if (stopped.Task.IsCompleted)
            {
                // With completion-stop disabled, Z may still be moving after RUN OFF.
                if (!stopFeedOnCompletion && sample.Error is { } feedbackError)
                    OnFaulted(feedbackError);
                else if (!stopFeedOnCompletion && sample.Status is { Alarm: > 0 } alarm)
                    OnFaulted(new InvalidOperationException(AdcControllerError.Describe(alarm.Alarm)));
                return;
            }
            var observedAt = Stopwatch.GetTimestamp();
            var queryMilliseconds = Stopwatch.GetElapsedTime(sample.StartedAt, sample.CompletedAt).TotalMilliseconds;
            statusSamples++;
            longestQueryMilliseconds = Math.Max(longestQueryMilliseconds, queryMilliseconds);
            // A rejected or unmatched valid reply supplies no RUN feedback or fastening result.
            // Await the monitor's next scheduled sample within the existing cycle timeout.
            if (sample.Rejection is not null)
            {
                rejectedSamples++;
                return;
            }
            if (sample.Error is { } error)
            {
                stopped.TrySetException(error);
                return;
            }
            if (sample.Status is not { } status)
                return;
            if (status.Running)
                lastRunningQueryAt = sample.StartedAt;
            if (status.Running && !runObserved)
            {
                runObserved = true;
                _logger.LogInformation(
                    "ADC {Port}/{Slave}: RUN ON observed; elapsed since START={Elapsed:F1} ms; "
                        + "status query={QueryElapsed:F1} ms; notification={Notification:F1} ms.",
                    _portName, _slaveAddress, Stopwatch.GetElapsedTime(cycleStartedAt, observedAt).TotalMilliseconds,
                    queryMilliseconds, Stopwatch.GetElapsedTime(sample.CompletedAt, observedAt).TotalMilliseconds);
            }
            if (status.Alarm != 0 || runObserved && !status.Running)
            {
                // Capture the time here; screen logging must not hold the status-monitor loop.
                completionObservedAt = DateTimeOffset.Now;
                stopped.TrySetResult(sample);
            }
        }
        _io.Faulted += OnFaulted;
        try
        {
            _io.CheckReady();
            if (_io.GetOutput(_start))
                throw new InvalidOperationException(UiText.Get("Turn START OFF before fastening."));
            _bus.Open(_portName, _baudRate, _slaveAddress);
            if (_requestedPreset is not { } preset)
                throw new InvalidOperationException(UiText.Get("Select an I/O fastening preset before starting."));
            if (PresetOutputValue != preset)
                throw new InvalidOperationException(UiText.Format($"Preset outputs no longer match preset {preset}."));
            // Recheck a repeat without resetting an alarm on the same bolt.
            if (stage == BoltFasteningStage.Retightening)
                RequireReady(await WaitForStatusAsync(timeout.Token, preset));
            else if (Monitor.Sample?.Status is not { } readyStatus
                || readyStatus.Preset != preset || !readyStatus.Ready || readyStatus.Running || readyStatus.Alarm != 0)
            {
                var currentStatus = Monitor.Sample?.Status;
                _logger.LogInformation(
                    "ADC {Port}/{Slave}: pre-START preset/READY recheck; requested preset={Preset}, actual preset={ActualPreset}, "
                        + "READY={Ready}, RUN={Running}, ALARM={Alarm}.",
                    _portName, _slaveAddress, preset, currentStatus?.Preset,
                    currentStatus?.Ready, currentStatus?.Running, currentStatus?.Alarm);
                await SelectPresetAsync(preset, timeout.Token);
            }
            else
                RequireReady(readyStatus);
            async Task<(ushort EventCount, ushort Preset)> StartFasteningAsync(CancellationToken token)
            {
                ushort initialEventCount = 0;
                if (dryRunMilliseconds == 0)
                {
                    eventReadStartedAt = Stopwatch.GetTimestamp();
                    var registers = await _bus.ReadRegistersAsync(_slaveAddress, AdcFunctionCode.ReadInputRegisters,
                        (ushort)AdcResultRegister.EventCount, 1, token);
                    eventReceivedAt = Stopwatch.GetTimestamp();
                    initialEventCount = registers[0];
                }

                if (stage != BoltFasteningStage.Retightening)
                    _io.SetOutput(_direction, false);
                await Task.Delay(PreStartDelayMilliseconds, token);
                token.ThrowIfCancellationRequested();
                if (_io.GetOutput(_direction))
                    throw new InvalidOperationException(UiText.Get("Check the tightening direction."));
                if (PresetOutputValue != preset)
                    throw new InvalidOperationException(UiText.Format($"Preset outputs no longer match preset {preset}."));

                timeout.CancelAfter(operationTimeoutMilliseconds);
                started = (initialEventCount, preset);
                if (dryRunMilliseconds == 0 || hasMotion)
                    Monitor.Sampled += OnStatusSampled;
                if (Monitor.IsTorqueCurveMonitoringRequested)
                    Monitor.BeginTorqueCurveCapture();
                token.ThrowIfCancellationRequested();
                _io.SetOutput(_start, true);
                Interlocked.Exchange(ref startedAt, Stopwatch.GetTimestamp());
                return (initialEventCount, preset);
            }

            // Keep the ADC queue quiet between the event reply and the START edge.
            eventQueuedAt = Stopwatch.GetTimestamp();
            var fastening = dryRunMilliseconds == 0
                ? await Monitor.EnqueueAsync(StartFasteningAsync, timeout.Token)
                : await StartFasteningAsync(timeout.Token);
            if (hasMotion && ioFailure is null)
            {
                // Use the shared monitor, accepting only queries begun after START was sent.
                var feedStatus = await Monitor.WaitForSampleAsync(startedAt, timeout.Token);
                while (!stopped.Task.IsCompleted && feedStatus.Alarm == 0
                    && (!feedStatus.Running || Monitor.Sample?.Status is not { Running: true, Alarm: 0 }))
                {
                    feedStatus = await Monitor.WaitForSampleAsync(Stopwatch.GetTimestamp(), timeout.Token);
                }
                timeout.Token.ThrowIfCancellationRequested();
                if (approachAsync is not null && !stopped.Task.IsCompleted && feedStatus.Alarm == 0)
                {
                    using var approachCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    var approaching = approachAsync(approachCancellation.Token);
                    if (await Task.WhenAny(approaching, stopped.Task) == stopped.Task)
                        approachCancellation.Cancel();
                    try
                    {
                        await approaching;
                    }
                    catch (OperationCanceledException) when (approachCancellation.IsCancellationRequested
                        && !timeout.IsCancellationRequested && stopped.Task.IsCompleted)
                    {
                        // Read this START's result even if the controller stopped during approach.
                    }
                }
                if (feedAsync is not null && !stopped.Task.IsCompleted && feedStatus.Alarm == 0)
                {
                    using var feedCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    var feeding = feedAsync(feedCancellation.Token);
                    if (await Task.WhenAny(feeding, stopped.Task) == stopped.Task
                        && (stopFeedOnCompletion || dryRunMilliseconds > 0
                            || !stopped.Task.IsCompletedSuccessfully
                            || (await stopped.Task).Status is not { Alarm: 0 }))
                    {
                        feedStopRequestedAt = Stopwatch.GetTimestamp();
                        feedCancellation.Cancel();
                    }
                    try
                    {
                        await feeding;
                    }
                    catch (OperationCanceledException) when (feedCancellation.IsCancellationRequested
                        && !timeout.IsCancellationRequested && stopped.Task.IsCompleted)
                    {
                        // RUN OFF stops Z feed; the controller result still belongs to this bolt.
                    }
                }
                if (dryRunMilliseconds > 0 && (stopped.Task.IsCompleted || feedStatus.Alarm != 0))
                {
                    finishedSample = await stopped.Task;
                    failure = new InvalidOperationException(finishedSample.Status!.Alarm != 0
                        ? AdcControllerError.Describe(finishedSample.Status.Alarm) : UiText.Get("RUN stopped during Z feed."));
                }
            }
            if (dryRunMilliseconds > 0)
            {
                Monitor.Sampled -= OnStatusSampled;
                if (failure is null)
                {
                    timeout.CancelAfter(Timeout.Infinite);
                    var remaining = TimeSpan.FromMilliseconds(dryRunMilliseconds) - Stopwatch.GetElapsedTime(startedAt);
                    if (remaining > TimeSpan.Zero)
                        await Task.Delay(remaining, timeout.Token);
                }
            }
            else
            {
                try
                {
                    finishedSample = await stopped.Task.WaitAsync(timeout.Token);
                    var finishedStatus = finishedSample.Status!;
                    Monitor.Sampled -= OnStatusSampled;
                    // Alarm 300 can arrive on either side of RUN OFF without a result event.
                    var forwardRunTimedOut = runObserved && finishedStatus.Alarm == ForwardRunTimeout
                        && finishedStatus.Preset == fastening.Preset && finishedStatus.Direction == AdcDirection.Fastening;
                    if (finishedStatus.Alarm != 0 && finishedStatus.Running)
                    {
                        fasteningTimedOut = forwardRunTimedOut;
                        failure = new InvalidOperationException(AdcControllerError.Describe(finishedStatus.Alarm));
                    }
                    if (failure is null)
                    {
                        _logger.LogInformation(
                            "ADC {Port}/{Slave}: reading fastening result; start event={StartEvent}; "
                                + "elapsed since START={Elapsed:F1} ms; sample to Z stop request={StopRequest:F1} ms; "
                                + "sample to result enqueue={Handoff:F1} ms.",
                            _portName, _slaveAddress, fastening.EventCount,
                            Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                            feedStopRequestedAt is { } requestedAt
                                ? Stopwatch.GetElapsedTime(finishedSample.CompletedAt, requestedAt).TotalMilliseconds : (double?)null,
                            Stopwatch.GetElapsedTime(finishedSample.CompletedAt).TotalMilliseconds);
                        resultQueuedAt = Stopwatch.GetTimestamp();
                        var result = await Monitor.EnqueueAsync(
                            token => _bus.ReadFasteningResultAsync(_slaveAddress, token), timeout.Token);
                        resultReceivedAt = Stopwatch.GetTimestamp();
                        lastResult = result;
                        var hasNewResult = result.EventCount != fastening.EventCount
                            && result.Status is AdcEventStatus.Error or AdcEventStatus.FasteningOk or AdcEventStatus.FasteningNg;
                        if (!hasNewResult)
                        {
                            fasteningTimedOut = forwardRunTimedOut;
                            failure = new InvalidOperationException(
                                UiText.Format($"RUN OFF, but no new completed fastening result: start event={fastening.EventCount}, event={result.EventCount}, status={result.Status}, alarm={Monitor.Sample?.Status?.Alarm}."));
                        }
                        else if (result.Status != AdcEventStatus.Error
                            && (result.Preset != fastening.Preset || result.Direction != AdcDirection.Fastening))
                            throw new InvalidOperationException(
                                UiText.Format($"ADC {_slaveAddress} result event {result.EventCount} does not match this fastening: preset {result.Preset}, direction {result.Direction}; expected preset {fastening.Preset}, Fastening."));
                        else
                        {
                            string? error = null;
                            if (result.Status == AdcEventStatus.Error || result.Error != 0)
                            {
                                var description = result.Error == 0
                                    ? UiText.Get("Error event received without an error code.")
                                    : AdcControllerError.Describe(result.Error);
                                error = UiText.Format($"ADC {_portName}/{_slaveAddress} controller error: {description} event={result.EventCount}, status={result.Status}.");
                            }
                            completed = new BoltResult(result.Status == AdcEventStatus.FasteningOk && error is null,
                                result.Torque, Error: error)
                            {
                                RecordedAt = DateTimeOffset.Now,
                                IsFasteningTimeout = result.Status == AdcEventStatus.Error && result.Error == ForwardRunTimeout
                                    && result.Preset == fastening.Preset && result.Direction == AdcDirection.Fastening,
                                Controller = new(_portName, _slaveAddress, result.EventCount,
                                    result.FasteningTimeMilliseconds, result.Preset, result.TargetTorque,
                                    result.TargetSpeedRpm, result.Angle1, result.Angle2, result.Angle3,
                                    result.ScrewCount, result.Error, (ushort)result.Direction, (ushort)result.Status,
                                    result.SnugAngle, result.Registers)
                                {
                                    TorqueCompensationPercent = result.Preset == preset ? torqueCompensationPercent : null,
                                },
                            };
                        }
                    }
                }
                catch (Exception exception) when (exception is AdcResponseException or AdcUnexpectedResponseException)
                {
                    failure = exception;
                }
                if (completed is not null)
                    resultReceived?.Invoke(completed);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && ioFailure is not null)
        {
            failure = ioFailure;
            throw failure;
        }
        catch (OperationCanceledException) when (dryRunMilliseconds > 0
            && operationTimeoutMilliseconds == dryRunMilliseconds
            && !cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested
            && (feedAsync is null || runObserved))
        {
            // The dry-run deadline includes Z feed. Its cancellation has already drained the move.
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            failure = new TimeoutException(
                UiText.Format($"ADC {_portName}/{_slaveAddress} fastening timed out after {operationTimeoutMilliseconds} ms; waiting for RUN ON then OFF / fastening result; RUN observed={runObserved}, last RUN={Monitor.Sample?.Status?.Running}; start event={started?.EventCount}, expected preset={started?.Preset}, last event={lastResult?.EventCount}, status={lastResult?.Status}, preset={lastResult?.Preset}, direction={lastResult?.Direction}, error={lastResult?.Error}; last status error={Monitor.Sample?.Error?.Message ?? Monitor.Sample?.Rejection ?? UiText.Get("None")}."));
            // Only the cycle deadline after START is a bolt NG. Device and operator cancellations stay separate.
            if (dryRunMilliseconds > 0 || startedAt == long.MaxValue)
                throw failure;
            fasteningTimedOut = true;
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            Monitor.Sampled -= OnStatusSampled;
            _io.Faulted -= OnFaulted;
            StopAfterOperation(failure);
            // Record the summary after START OFF; diagnostics must not hold the motor on.
            var stoppedAt = Stopwatch.GetTimestamp();
            _logger.LogInformation(
                "ADC {Port}/{Slave}: pre-START timing; preset={Preset}, start event={StartEvent}, START sent={StartSent}; "
                    + "preset/READY check={ReadyMs:F1} ms; event queue wait={QueueMs:F1} ms, event read={ReadMs:F1} ms; "
                    + "event reply to START={PostReadMs:F1} ms; entry to START={TotalMs:F1} ms.",
                _portName, _slaveAddress, started?.Preset ?? _requestedPreset, started?.EventCount, startedAt != long.MaxValue,
                eventQueuedAt is { } queuedAt
                    ? Stopwatch.GetElapsedTime(preparationStartedAt, queuedAt).TotalMilliseconds : (double?)null,
                eventQueuedAt is { } queueStartedAt && eventReadStartedAt is { } readStartedAt
                    ? Stopwatch.GetElapsedTime(queueStartedAt, readStartedAt).TotalMilliseconds : (double?)null,
                eventReadStartedAt is { } readingAt && eventReceivedAt is { } readFinishedAt
                    ? Stopwatch.GetElapsedTime(readingAt, readFinishedAt).TotalMilliseconds : (double?)null,
                eventReceivedAt is { } replyAt && startedAt != long.MaxValue
                    ? Stopwatch.GetElapsedTime(replyAt, startedAt).TotalMilliseconds : (double?)null,
                startedAt != long.MaxValue
                    ? Stopwatch.GetElapsedTime(preparationStartedAt, startedAt).TotalMilliseconds : (double?)null);
            if (finishedSample is { } completionSample)
            {
                _logger.LogInformation(
                    "ADC {Port}/{Slave}: completion observed; observed at={ObservedAt:yyyy-MM-dd HH:mm:ss.fff zzz}; "
                        + "start event={StartEvent}; RUN={Running}, ALARM={Alarm}; START to sample={Elapsed:F1} ms; "
                        + "samples={Samples}, rejected={Rejected}; longest query={LongestQuery:F1} ms; "
                        + "final query={QueryElapsed:F1} ms; last RUN query start to completion sample={RunGap:F1} ms.",
                    _portName, _slaveAddress, completionObservedAt, started?.EventCount,
                    completionSample.Status?.Running, completionSample.Status?.Alarm,
                    Stopwatch.GetElapsedTime(startedAt, completionSample.CompletedAt).TotalMilliseconds,
                    statusSamples, rejectedSamples, longestQueryMilliseconds,
                    Stopwatch.GetElapsedTime(completionSample.StartedAt, completionSample.CompletedAt).TotalMilliseconds,
                    lastRunningQueryAt is { } runningAt
                        ? Stopwatch.GetElapsedTime(runningAt, completionSample.CompletedAt).TotalMilliseconds : (double?)null);
            }
            else if (failure is TimeoutException && startedAt != long.MaxValue)
            {
                _logger.LogWarning(
                    "ADC {Port}/{Slave}: fastening timeout; RUN observed={RunObserved}, samples={Samples}, rejected={Rejected}.",
                    _portName, _slaveAddress, runObserved, statusSamples, rejectedSamples);
            }
            if (finishedSample is { } sample
                && completed?.Controller is { } controller
                && resultReceivedAt is { } receivedAt
                && resultQueuedAt is { } queued)
            {
                _logger.LogInformation(
                    "ADC {Port}/{Slave}: cycle timing; result event={ResultEvent}; "
                        + "START to result={Elapsed:F1} ms; controller fastening={ControllerTime} ms; "
                        + "difference (includes mechanical/start time)={Difference:F1} ms; "
                        + "completion sample to result={CompletionToResult:F1} ms; result queue/read={ResultRead:F1} ms; "
                        + "result to STOP cleanup complete={Stop:F1} ms.",
                    _portName, _slaveAddress, controller.EventCount,
                    Stopwatch.GetElapsedTime(startedAt, receivedAt).TotalMilliseconds,
                    controller.FasteningTimeMilliseconds,
                    Stopwatch.GetElapsedTime(startedAt, receivedAt).TotalMilliseconds - controller.FasteningTimeMilliseconds,
                    Stopwatch.GetElapsedTime(sample.CompletedAt, receivedAt).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(queued, receivedAt).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(receivedAt, stoppedAt).TotalMilliseconds);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (ioFailure is not null)
            throw ioFailure;
        if (completed is null && Monitor.Sample?.Status is { Alarm: > 0 } status)
            failure ??= new InvalidOperationException(AdcControllerError.Describe(status.Alarm));
        if (failure is not null)
        {
            completed = new BoltResult(false, null,
                Error: $"ADC {_portName}/{_slaveAddress}: {UiText.Get(failure)}")
            {
                IsFasteningTimeout = fasteningTimedOut,
            };
            if (fasteningTimedOut)
                resultReceived?.Invoke(completed);
        }

        if (completed is { IsFasteningTimeout: true })
        {
            // START OFF alone does not confirm that the driver stopped. Alarm 300 can remain latched.
            var stoppedStatus = await WaitForStatusAsync(cancellationToken, waitForStop: true);
            if (stoppedStatus.Alarm != ForwardRunTimeout || stoppedStatus.Running || _io.GetOutput(_start))
                RequireReady(stoppedStatus);
        }
        if (completed is not null)
            return completed;

        if (dryRunMilliseconds > 0)
            return new BoltResult(true, null, BoltResultSource.DryRun);

        throw new InvalidOperationException(UiText.Get("ADC fastening ended without a result."));
    }

    public void Stop()
    {
        // START is held while running; OFF stops the controller, including on timeout.
        _io.SetOutput(_start, false);
        _logger.LogInformation("ADC {Port}/{Slave}: I/O START OFF.", _portName, _slaveAddress);
    }

    private void StopAfterOperation(Exception? failure)
    {
        try
        {
            Stop();
        }
        catch (Exception stopError) when (failure is not null)
        {
            throw new AggregateException(UiText.Get("ADC operation and STOP cleanup both failed."), failure, stopError);
        }
    }
}
