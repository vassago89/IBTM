using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HComm.Common;
using HComm.Device;
using IBTM.Core;
using IBTM.Device;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using HantasComm = HComm.HComm;

namespace IBTM.Hantas;

public sealed class AdcBus : IAdcBus, IDisposable
{
    private readonly HantasSettings _settings;
    private readonly ILogger<AdcBus> _logger;
    private readonly SemaphoreSlim _exchange;
    private readonly Lock _stateGate;
    private readonly List<byte> _received;
    private readonly List<int> _torqueCurveWords;
    private long _torqueCurveBlockStartedAt;
    private int _torqueCurveNextBlock;
    private int _torqueCurveBlockCount;
    private HantasComm? _communication;
    private TaskCompletionSource<AdcResponse>? _pending;
    private Command _command;
    private ushort _address;
    private ushort _countOrValue;
    private byte _slaveAddress;
    private byte[] _transmitted;

    public AdcBus(HantasSettings settings, ILogger<AdcBus>? logger = null,
        ILogger<AdcStatusMonitor>? monitorLogger = null)
    {
        _settings = settings;
        _logger = logger ?? NullLogger<AdcBus>.Instance;
        _exchange = new(1, 1);
        _stateGate = new();
        _received = new();
        _torqueCurveWords = new();
        _transmitted = [];
        Monitor = new(this, monitorLogger);
    }

    // Tests supply HComm with an in-memory IHComm transport, without opening hardware.
    internal AdcBus(HantasComm communication, byte slaveAddress = 0, HantasSettings? settings = null)
        : this(settings ?? new())
    {
        _slaveAddress = slaveAddress;
        Attach(communication);
    }

    public AdcStatusMonitor Monitor { get; }
    public event Action<AdcFrameDirection, byte[]>? FrameTransferred;
    public bool IsOpen => _communication?.State is ConnectionState.Connecting or ConnectionState.Connected;
    public string PortName { get; private set; } = string.Empty;
    public int BaudRate { get; private set; }
    public string[] PortNames => HcSerial.GetPortNames().Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public void Open(string portName, int baudRate, byte slaveAddress = 0)
    {
        if (slaveAddress > 15)
            throw new ArgumentOutOfRangeException(nameof(slaveAddress), UiText.Get("HComm serial slave must be 0–15."));
        if (IsOpen)
        {
            if (!string.Equals(PortName, portName, StringComparison.OrdinalIgnoreCase)
                || BaudRate != baudRate || _slaveAddress != slaveAddress)
                throw new InvalidOperationException(
                    UiText.Format($"ADC is connected to {PortName}/{_slaveAddress} at {BaudRate} baud; requested {portName}/{slaveAddress} at {baudRate} baud. Disconnect first."));
            return;
        }

        Close();
        var communication = new HantasComm();
        communication.SetUp(CommType.Serial);
        Attach(communication);
        PortName = portName;
        BaudRate = baudRate;
        _slaveAddress = slaveAddress;
        if (!communication.Connect(portName, baudRate, slaveAddress))
        {
            Close();
            throw new IOException(UiText.Format($"HComm could not open ADC {portName}/{slaveAddress} at {baudRate} baud."));
        }
        _logger.LogInformation("ADC [{Port}/{Slave}] opened with HComm {Version} at {BaudRate} baud.",
            PortName, slaveAddress, typeof(HantasComm).Assembly.GetName().Version, baudRate);
    }

    private void Attach(HantasComm communication)
    {
        // The existing monitor owns acquisition; do not inject idle Info queries into it.
        communication.AutoRequestInfo = false;
        // The request loop reports communication failures; HComm must not disconnect independently.
        communication.AutoDisconnect = false;
        communication.ReceivedMsg = OnReceived;
        communication.SendReceiveMsg = OnSendReceive;
        communication.ChangedConnection = OnConnectionChanged;
        _communication = communication;
    }

    public void Close()
    {
        Monitor.Stop();
        var communication = Interlocked.Exchange(ref _communication, null);
        lock (_stateGate)
        {
            _pending?.TrySetException(new IOException(UiText.Format($"ADC {PortName}/{_slaveAddress} disconnected.")));
            _torqueCurveWords.Clear();
            _torqueCurveNextBlock = 0;
        }
        if (communication is null)
            return;
        communication.ReceivedMsg = null;
        communication.SendReceiveMsg = null;
        communication.ChangedConnection = null;
        if (communication.State is ConnectionState.Connecting or ConnectionState.Connected)
            communication.Close();
    }

    public void Dispose()
    {
        Close();
    }

    public async Task<ushort[]> ReadRegistersAsync(byte slaveAddress, AdcFunctionCode function,
        ushort address, ushort count, CancellationToken cancellationToken = default)
    {
        var command = function switch
        {
            AdcFunctionCode.ReadHoldingRegisters => Command.Read,
            AdcFunctionCode.ReadInputRegisters => Command.Mor,
            _ => throw new ArgumentOutOfRangeException(nameof(function)),
        };
        var response = await ExchangeAsync(slaveAddress, command, address, count, cancellationToken);
        return response.RequireSuccess().Select(value => checked((ushort)value)).ToArray();
    }

    public async Task WriteRegisterAsync(byte slaveAddress, ushort address, ushort value,
        CancellationToken cancellationToken = default)
    {
        var response = await ExchangeAsync(slaveAddress, Command.Write, address, value, cancellationToken);
        response.RequireSuccess();
    }

    public async Task<byte[]> ReadDeviceInformationAsync(byte slaveAddress,
        CancellationToken cancellationToken = default)
    {
        var response = await ExchangeAsync(slaveAddress, Command.Info, 0, 0, cancellationToken);
        return response.RequireSuccess().Select(value => checked((byte)value)).ToArray();
    }

    public async Task<byte[]> RequestTorqueCurveAsync(byte slaveAddress,
        CancellationToken cancellationToken = default)
    {
        var response = await ExchangeAsync(slaveAddress, Command.GraphAd, 4200, 1, cancellationToken);
        response.RequireSuccess();
        return response.Frame;
    }

    public async Task<byte[]> CaptureDeviceInformationAsync(byte slaveAddress, int durationMilliseconds,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(durationMilliseconds);
        var response = await ExchangeAsync(slaveAddress, Command.Info, 0, 0,
            cancellationToken, durationMilliseconds);
        return response.Frame;
    }

    public async Task<(AdcControllerStatus? Status, string? Rejection)> ReadControllerStatusAsync(
        byte slaveAddress, CancellationToken cancellationToken = default)
    {
        // Seven status words are distinct from the fourteen-word result.
        var response = await ExchangeAsync(slaveAddress, Command.Mor,
            (ushort)AdcStatusRegister.Preset, AdcControllerStatus.RegisterCount, cancellationToken);
        if (response.Rejection is { } rejection && response.ErrorCode is not (0 or 255))
            return (null, rejection);
        var values = response.RequireSuccess().Select(value => checked((ushort)value)).ToArray();
        return (AdcControllerStatus.FromRegisters(values), null);
    }

    private async Task<AdcResponse> ExchangeAsync(byte slaveAddress, Command command,
        ushort address, ushort countOrValue, CancellationToken cancellationToken, int? captureMilliseconds = null)
    {
        await _exchange.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var communication = _communication;
            if (!IsOpen || communication is null)
                throw new IOException(UiText.Get("Hantas ADC is not connected."));
            if (slaveAddress != _slaveAddress)
                throw new InvalidOperationException(UiText.Get("Disconnect ADC before changing its slave address."));
            var pending = new TaskCompletionSource<AdcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_stateGate)
            {
                _command = command;
                _address = address;
                _countOrValue = countOrValue;
                _received.Clear();
                _transmitted = [];
                _pending = pending;
                if (command == Command.GraphAd)
                {
                    _torqueCurveWords.Clear();
                    _torqueCurveNextBlock = 0;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var startedAt = Stopwatch.GetTimestamp();
            var graphBlock = 1;
            var attempts = captureMilliseconds is null && command is Command.Read or Command.Mor or Command.Info
                ? _settings.ReadAttempts : 1;
            var attempt = 1;
            AdcResponse response;
            while (true)
            {
                bool accepted;
                switch (command)
                {
                    case Command.Read:
                        accepted = communication.GetParam(address, countOrValue, merge: true);
                        break;
                    case Command.Mor:
                        accepted = communication.GetState(address, countOrValue);
                        break;
                    case Command.Write:
                        accepted = communication.SetParam(address, countOrValue);
                        break;
                    case Command.Info:
                        accepted = communication.GetInfo();
                        break;
                    case Command.GraphAd:
                        accepted = communication.GetGraph(address, countOrValue);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(command));
                }
                if (!accepted)
                    throw new IOException(UiText.Format($"HComm did not queue {command}, address={address}, data={countOrValue}."));

                // An automatic event can remove HComm's queue entry. Our pending request
                // still owns the reply and timeout; no next request is sent before it ends.
                try
                {
                    response = await pending.Task.WaitAsync(
                        TimeSpan.FromMilliseconds(_settings.SdkCompletionTimeoutMilliseconds)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    Close();
                    throw new TimeoutException(UiText.Format($"HComm did not finish ADC {PortName}/{slaveAddress} {command}; connection closed."));
                }
                if (response.ErrorCode is 0 or 255 && attempt < attempts)
                {
                    // The SDK has finished this read. Keep the bus until the same read succeeds
                    // or exhausts the existing budget; missing feedback is unknown while retrying.
                    Monitor.InvalidateSample(response.Rejection!);
                    cancellationToken.ThrowIfCancellationRequested();
                    attempt++;
                    _logger.LogWarning(
                        "ADC {Port}/{Slave}: retrying read {Attempt}/{Attempts}; request={Command}, address={Address}, data={Data}.",
                        PortName, slaveAddress, attempt, attempts, command, address, countOrValue);
                    lock (_stateGate)
                    {
                        _received.Clear();
                        _transmitted = [];
                        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        _pending = pending;
                    }
                    continue;
                }
                lock (_stateGate)
                {
                    if (command != Command.GraphAd || response.Rejection is not null)
                        break;
                    if (response.Values.Length > 0 && (response.Values[0] & 0xFF) != graphBlock)
                        throw new InvalidDataException(UiText.Format($"ADC graph restarted before block {graphBlock} was received."));
                    if (_torqueCurveNextBlock == 0)
                        break;
                    graphBlock++;
                    // ADC returns one block per GetGraph. Keep the bus for the entire curve,
                    // but complete each SDK request before asking for the next block.
                    pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pending = pending;
                }
            }
            if (captureMilliseconds is { } duration)
            {
                var remaining = TimeSpan.FromMilliseconds(duration) - Stopwatch.GetElapsedTime(startedAt);
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
                lock (_stateGate)
                    response = response with { Frame = _received.ToArray() };
            }
            cancellationToken.ThrowIfCancellationRequested();
            return response;
        }
        finally
        {
            lock (_stateGate)
                _pending = null;
            _exchange.Release();
        }
    }

    private void OnSendReceive(byte[] packet, bool send)
    {
        lock (_stateGate)
        {
            if (send)
                _transmitted = packet.ToArray();
            else if (_pending is not null)
                _received.AddRange(packet);
        }
        FrameTransferred?.Invoke(send ? AdcFrameDirection.Transmit : AdcFrameDirection.Receive, packet);
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("ADC [{Port}] HComm {Direction} {Frame}",
                PortName, send ? "TX" : "RX RAW", Convert.ToHexString(packet));
    }

    private void OnReceived(Command command, int address, int[]? values)
    {
        lock (_stateGate)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("ADC [{Port}] HComm decoded {Command}, address={Address}, values={Values}.",
                    PortName, command, address, values is null ? "null" : string.Join(",", values));
            if (command == Command.Mor && values is { Length: AdcFasteningResult.RegisterCount })
            {
                // A result read uses this block. Other requests must
                // keep waiting for their own response, even if HComm removes its entry.
                if (_pending is null || _command != Command.Mor
                    || _address != (ushort)AdcResultRegister.EventCount
                    || _countOrValue != AdcFasteningResult.RegisterCount)
                {
                    // Keep unsolicited data out of the pending request's raw reply,
                    // including when event and graph frames share one serial read.
                    var payload = new byte[1 + values.Length * 2];
                    payload[0] = (byte)(values.Length * 2);
                    for (var index = 0; index < values.Length; index++)
                        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(1 + index * 2), (ushort)values[index]);
                    var eventFrame = AdcRtuFrame.Build(_slaveAddress, AdcFunctionCode.ReadInputRegisters, payload);
                    var offset = CollectionsMarshal.AsSpan(_received).IndexOf(eventFrame);
                    if (offset >= 0)
                        _received.RemoveRange(offset, eventFrame.Length);
                    return;
                }
            }
            if (command == Command.GraphAd)
            {
                // ADC returns C8 / length 1 / 00 when no curve is available. HComm validates
                // the frame CRC but supplies null values because there are no 16-bit words.
                if (values is null && _received is [var slave, 0xC8, 1, 0, _, _] && slave == _slaveAddress)
                {
                    _logger.LogDebug("ADC {Port}/{Slave}: no torque curve available.", PortName, _slaveAddress);
                    if (_command == Command.GraphAd)
                        _pending?.TrySetResult(new([], _received.ToArray()));
                    return;
                }
                try
                {
                    if (values is not { Length: > 1 })
                        throw new InvalidDataException(UiText.Get("ADC graph block has no samples."));
                    // HComm decodes words; C8's first word contains the block number and total.
                    var block = values[0] & 0xFF;
                    var count = (values[0] >> 8) & 0xFF;
                    // During a requested curve, validate a repeated first block before publishing it.
                    // Unsolicited curves can start a new sequence outside that request.
                    if (block == 1 && (_torqueCurveNextBlock == 0 || _command != Command.GraphAd
                        || _pending is not { Task.IsCompleted: false }))
                    {
                        _torqueCurveWords.Clear();
                        _torqueCurveNextBlock = 1;
                        _torqueCurveBlockCount = count;
                        _torqueCurveBlockStartedAt = Stopwatch.GetTimestamp();
                    }
                    if (count == 0 || block == 0 || block > count
                        || count != _torqueCurveBlockCount || block != _torqueCurveNextBlock)
                        throw new InvalidDataException(
                            UiText.Format($"ADC graph block sequence: {block}/{count}, expected {_torqueCurveNextBlock}/{_torqueCurveBlockCount}."));
                    _torqueCurveWords.AddRange(values.AsSpan(1));
                    _torqueCurveNextBlock++;
                    if (block == count)
                    {
                        if (Monitor.TorqueCurveCaptureStartedAt != 0
                            && _torqueCurveBlockStartedAt >= Monitor.TorqueCurveCaptureStartedAt)
                        {
                            var curve = AdcTorqueCurve.FromRegisters(_torqueCurveWords, _torqueCurveBlockStartedAt);
                            Monitor.ReceiveTorqueCurve(curve);
                        }
                        _torqueCurveWords.Clear();
                        _torqueCurveNextBlock = 0;
                    }
                }
                catch (InvalidDataException exception)
                {
                    _torqueCurveWords.Clear();
                    _torqueCurveNextBlock = 0;
                    if (Monitor.TorqueCurveCaptureStartedAt != 0)
                        Monitor.ReceiveTorqueCurve(null, UiText.Get("Invalid ADC torque curve data"));
                    _logger.LogWarning(exception, "ADC {Port}/{Slave} torque curve rejected.", PortName, _slaveAddress);
                }
                if (_command != Command.GraphAd)
                    return;
            }
            if (_pending is null || _pending.Task.IsCompleted)
                return;
            var frame = _received.ToArray();
            byte? errorCode = null;
            string? rejection = null;
            if (command == Command.Error)
            {
                errorCode = values is { Length: > 0 } ? checked((byte)values[0]) : null;
                // HComm can time out on a 4+1 byte split. Recover only the status rejection,
                // never RUN or alarm feedback from a timed-out request.
                if (errorCode == 0 && _command == Command.Mor
                    && _address == (ushort)AdcStatusRegister.Preset && _countOrValue == AdcControllerStatus.RegisterCount
                    && frame is [var replySlave, 0x84, 0x03, _, _] && replySlave == _slaveAddress
                    && AdcRtuFrame.CalculateCrc(frame.AsSpan(0, 3)) == BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(3)))
                {
                    errorCode = frame[2];
                    _logger.LogDebug("ADC {Port}/{Slave}: HComm timed out with a complete status rejection (0x03).",
                        PortName, _slaveAddress);
                }
                rejection = errorCode switch
                {
                    0 => UiText.Get("HComm response timeout (0x00)"),
                    255 => UiText.Get("HComm CRC error (0xFF)"),
                    { } code => UiText.Format($"HComm controller rejection (0x{code:X2})"),
                    null => UiText.Get("HComm error: missing error code"),
                };
            }
            // HComm attaches its raw callback after the first valid frame connects the port.
            // That decoded reply is valid even though its raw bytes were not forwarded.
            else if ((_received.Count > 0 && _received[0] != _slaveAddress)
                || command != _command || values is null
                || (command is Command.Read or Command.Mor && values.Length != _countOrValue)
                || (command == Command.Write
                    && (values.Length != 2 || values[0] != _address || values[1] != _countOrValue)))
                rejection = UiText.Format($"HComm reply mismatch: received {command}, address={address}, values={values?.Length}");
            if (rejection is not null)
            {
                rejection += UiText.Format($"; request={_command}, address={_address}, data={_countOrValue}; TX={Convert.ToHexString(_transmitted)}; RX={Convert.ToHexString(frame)}.");
                _logger.LogWarning("ADC [{Port}/{Slave}] {Rejection}", PortName, _slaveAddress, rejection);
            }
            _pending.TrySetResult(new(values ?? [], frame, rejection, errorCode));
        }
    }

    private void OnConnectionChanged(bool connected)
    {
        _logger.LogInformation("ADC [{Port}] HComm connection={Connected}.", PortName, connected);
        if (connected)
            return;
        lock (_stateGate)
            _pending?.TrySetException(new IOException(UiText.Format($"HComm ADC {PortName}/{_slaveAddress} disconnected.")));
        Monitor.Stop();
    }
}

internal sealed record AdcResponse(int[] Values, byte[] Frame, string? Rejection = null, byte? ErrorCode = null)
{
    public int[] RequireSuccess()
    {
        if (Rejection is { } rejection)
        {
            if (ErrorCode == 0)
                throw new TimeoutException(rejection);
            if (ErrorCode == 255)
                throw new InvalidDataException(rejection);
            if (ErrorCode is { } code)
                throw new AdcResponseException(code, rejection);
            throw new AdcUnexpectedResponseException(rejection);
        }
        return Values;
    }
}

