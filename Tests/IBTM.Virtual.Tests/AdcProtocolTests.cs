using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IBTM.Core;
using IBTM.Device;
using IBTM.Hantas;
using IBTM.UI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IBTM.Virtual.Tests;

public sealed class AdcProtocolTests
{
    [Fact]
    public async Task HCommOwnsReadWriteInfoAndAdcGraphRequests()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        var read = bus.ReadRegistersAsync(0, AdcFunctionCode.ReadHoldingRegisters, 10, 1);
        Assert.Equal(AdcRtuFrame.Build(0, AdcFunctionCode.ReadHoldingRegisters, [0, 10, 0, 1]),
            await transport.NextRequestAsync());
        transport.Receive(AdcRtuFrame.Build(0, AdcFunctionCode.ReadHoldingRegisters, [2, 0x12, 0x34]));
        Assert.Equal(new ushort[] { 0x1234 }, await read);

        var write = bus.WriteRegisterAsync(0, 4004, 2);
        var request = await transport.NextRequestAsync();
        Assert.Equal(AdcRtuFrame.Build(0, AdcFunctionCode.WriteSingleRegister, [0x0F, 0xA4, 0, 2]), request);
        transport.Receive(request);
        await write;

        var info = bus.ReadDeviceInformationAsync(0);
        Assert.Equal(AdcRtuFrame.Build(0, AdcFunctionCode.RequestDeviceInformation, []), await transport.NextRequestAsync());
        transport.Receive(AdcRtuFrame.Build(0, AdcFunctionCode.RequestDeviceInformation, [2, 0x12, 0x34]));
        Assert.Equal(new byte[] { 0x12, 0x34 }, await info);

        var graph = bus.RequestTorqueCurveAsync(0);
        Assert.Equal(AdcRtuFrame.Build(0, AdcFunctionCode.RequestTorqueCurve, [0]), await transport.NextRequestAsync());
        var frame = AdcRtuFrame.Build(0, AdcFunctionCode.RequestTorqueCurve, [4, 1, 1, 0xFF, 0xFE]);
        transport.Receive(frame[..3]);
        Assert.False(graph.IsCompleted);
        transport.Receive(frame[3..]);
        Assert.Equal(frame, await graph);
    }

    [Theory]
    [InlineData("018602C3A1", 2)]
    [InlineData("0184030301", 3)]
    [InlineData("018C0304C1", 3)]
    public async Task HCommReplaysEquipmentErrorsWithRequestAndRawBytes(string rx, byte code)
    {
        using var transport = new HCommTransportStub(1);
        using var bus = new AdcBus(transport.Communication, 1);
        var reading = bus.ReadRegistersAsync(1, AdcFunctionCode.ReadInputRegisters, 3200, 14);
        var tx = await transport.NextRequestAsync();
        transport.Receive(Convert.FromHexString(rx));
        var error = await Assert.ThrowsAsync<AdcResponseException>(() => reading);
        Assert.Equal(code, error.ErrorCode);
        Assert.Contains("request=Mor, address=3200, data=14", error.Message);
        Assert.Contains($"TX={Convert.ToHexString(tx)}", error.Message);
        Assert.Contains($"RX={rx}", error.Message);
    }

    [Fact]
    public async Task SplitStatusRejectionWaitsForFreshFeedbackAfterHCommTimeout()
    {
        using var transport = new HCommTransportStub(1);
        using var bus = new AdcBus(transport.Communication, 1, new() { ReadAttempts = 3 });
        await bus.Monitor.StartAsync(1, CancellationToken.None);
        var feedback = bus.Monitor.WaitForSampleAsync(0, CancellationToken.None);
        var request = await transport.NextRequestAsync();
        // First read gets no reply. HComm drops the first four bytes of the next reply.
        Assert.Equal(request, await transport.NextRequestAsync());
        transport.Receive(Convert.FromHexString("01840303"));
        transport.Receive([0x01]);
        Assert.Equal(request, await transport.NextRequestAsync());
        Assert.Contains("0x03", bus.Monitor.Sample?.Rejection);
        Assert.Null(bus.Monitor.Sample?.Status);

        // The leftover byte makes HComm miss this RUN OFF frame too.
        transport.Receive(Convert.FromHexString("01040E0002000000010001000000000000B735"));
        Assert.Equal(request, await transport.NextRequestAsync());
        Assert.False(feedback.IsCompleted);
        transport.Receive(AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters,
            [14, 0, 2, 0, 0, 0, 0, 0, 0, 0, 1, 0, 125, 0, 0]));
        var status = await feedback.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(status.Running);
        Assert.Equal(125, status.Alarm);
    }

    [Fact]
    public async Task SplitStatusRejectionWithInvalidCrcStillTimesOut()
    {
        using var transport = new HCommTransportStub(1);
        using var bus = new AdcBus(transport.Communication, 1, new() { ReadAttempts = 1 });
        var status = bus.ReadControllerStatusAsync(1);
        await transport.NextRequestAsync();
        transport.Receive(Convert.FromHexString("01840303"));
        transport.Receive([0x02]);
        await Assert.ThrowsAsync<TimeoutException>(() => status);
    }

    [Fact]
    public async Task HCommStatusRejectsUnknownFeedbackAndAcceptsTheNextSample()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        var status = bus.ReadControllerStatusAsync(0);
        await transport.NextRequestAsync();
        transport.Receive(Convert.FromHexString("018C0304C1"));
        var rejected = await status;
        Assert.Null(rejected.Status);
        Assert.Contains("0x03", rejected.Rejection);
        status = bus.ReadControllerStatusAsync(0);
        await transport.NextRequestAsync();
        transport.Receive(AdcRtuFrame.Build(0, AdcFunctionCode.ReadInputRegisters,
            [14, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0]));
        Assert.True((await status).Status?.Ready);
    }

    [Theory]
    [InlineData("014F", "0087", 335, 135)]
    [InlineData("0087", "007D", 135, 125)]
    [InlineData("007D", "014F", 125, 335)]
    [InlineData("0000", "0000", 0, 0)]
    public async Task HCommReadsCurrentAlarmAndResultErrorAsSeparateWords(
        string alarmHex, string errorHex, ushort alarm, ushort error)
    {
        using var transport = new HCommTransportStub(1);
        using var bus = new AdcBus(transport.Communication, 1);
        var status = bus.ReadControllerStatusAsync(1);
        Assert.Equal(AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters, [0x0C, 0xE7, 0, 7]),
            await transport.NextRequestAsync());
        // 3303–3309. Split the alarm word at the serial receive boundary.
        var frame = AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters,
            Convert.FromHexString($"0E00020000000100000000{alarmHex}0001"));
        transport.Receive(frame[..14]);
        transport.Receive(frame[14..]);
        Assert.Equal(alarm, (await status).Status!.Alarm);

        var result = ((IAdcBus)bus).ReadFasteningResultAsync(1);
        Assert.Equal(AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters, [0x0C, 0x80, 0, 14]),
            await transport.NextRequestAsync());
        // 3200–3213. Both the event count and the screw count are 135.
        transport.Receive(AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters,
            Convert.FromHexString($"1C008703450002030C0370012C0064000100650087{errorHex}000000020000")));
        var received = await result;
        Assert.Equal(135, received.EventCount);
        Assert.Equal(135, received.ScrewCount);
        Assert.Equal(error, received.Error);
    }

    [Fact]
    public async Task HCommUnsolicitedResultCannotReplaceTheCurrentAlarm()
    {
        using var transport = new HCommTransportStub(1);
        using var bus = new AdcBus(transport.Communication, 1);
        var status = bus.ReadControllerStatusAsync(1);
        await transport.NextRequestAsync();

        // Both replies use 0x04. The earlier event has 135 in its speed and error words.
        transport.Receive(AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters,
            Convert.FromHexString("1C000103450002030C0370008700640001006500010087000000020000")));
        Assert.False(status.IsCompleted);
        transport.Receive(AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters,
            Convert.FromHexString("0E00020000000000000000014F0000")));
        var response = await status;
        Assert.Null(response.Rejection);
        Assert.Equal(335, response.Status!.Alarm);
    }

    [Fact]
    public async Task HCommFirstDecodedStatusDoesNotRequireTheRawCallbackAttachedByThatReply()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication, 1);
        var status = bus.ReadControllerStatusAsync(1);
        await transport.NextRequestAsync();
        // HcSerial reports raw bytes before its first valid frame establishes the connection.
        // HComm attaches its raw callback during that connection notification.
        transport.Receive(AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters,
            [14, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0]),
            rawBeforeConnection: true);
        var response = await status;
        Assert.Null(response.Rejection);
        Assert.True(response.Status?.Ready);
    }

    [Fact]
    public async Task HCommKeepsGraphEventsSeparateFromStatusReplies()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        bus.Monitor.BeginTorqueCurveCapture();
        AdcTorqueCurve? curve = null;
        bus.Monitor.TorqueCurveReceived += received => curve = received;
        var status = bus.ReadControllerStatusAsync(0);
        await transport.NextRequestAsync();
        transport.Receive(GraphBlock(2, 1, [1, 0, 2, 1, 3, 250, 125, 120]));
        Assert.False(status.IsCompleted);
        Assert.Null(curve);
        // The remaining block arrives with a status reply in the same serial read.
        var last = GraphBlock(2, 2, [1000, 10, 20, 0, 0, 2, 0, -25, 50, 120]);
        var statusFrame = AdcRtuFrame.Build(0, AdcFunctionCode.ReadInputRegisters,
            [14, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        transport.Receive([.. last, .. statusFrame]);
        Assert.False(status.IsCompleted);
        transport.Receive([]);
        Assert.True((await status).Status?.Ready);
        Assert.NotNull(curve);
        Assert.Equal(new double[] { -0.25, 0.5, 1.2 }, curve.Torques);
        Assert.Null(curve.Angles);
        Assert.Equal(10, curve.SampleMilliseconds);
        Assert.Equal(250, curve.FasteningMilliseconds);
        Assert.Equal(1.25, curve.TargetTorque);
        Assert.Equal(1.2, curve.FinalTorque);
        Assert.Equal(2, curve.ScrewCount);
        Assert.Null(bus.Monitor.TorqueCurveError);

        // Also collect a complete unsolicited graph while no request is outstanding.
        bus.Monitor.BeginTorqueCurveCapture();
        curve = null;
        transport.Receive(GraphBlock(1, 1, [1, 0, 1, 1, 2, 10, 100, 90, 1000, 0, 0, 0, 0, 1, 0, 10, 90]));
        Assert.NotNull(curve);
        Assert.Equal(new double[] { 0.1, 0.9 }, curve.Torques);
    }

    private static byte[] GraphBlock(byte total, byte block, int[] words, byte slaveAddress = 0)
    {
        var data = new byte[3 + words.Length * 2];
        data[0] = checked((byte)(data.Length - 1));
        data[1] = total;
        data[2] = block;
        for (var index = 0; index < words.Length; index++)
            BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(3 + index * 2), unchecked((short)words[index]));
        return AdcRtuFrame.Build(slaveAddress, AdcFunctionCode.RequestTorqueCurve, data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HCommEmptyGraphReplyDoesNotBecomeACurveOrBlockFollowingStatus(bool captureStarted)
    {
        using var transport = new HCommTransportStub(1);
        using var bus = new AdcBus(transport.Communication, 1);
        if (captureStarted)
            bus.Monitor.BeginTorqueCurveCapture();
        AdcTorqueCurve? curve = null;
        bus.Monitor.TorqueCurveReceived += received => curve = received;
        var graph = bus.RequestTorqueCurveAsync(1);
        Assert.Equal(Convert.FromHexString("01C80077C0"), await transport.NextRequestAsync());
        // Exact equipment response: one data byte, 00, with a valid CRC.
        var empty = Convert.FromHexString("01C8010081B6");
        transport.Receive(empty[..3]);
        transport.Receive(empty[3..]);
        Assert.Equal(empty, await graph);
        Assert.Null(curve);
        Assert.Null(bus.Monitor.TorqueCurveError);
        Assert.True(bus.IsOpen);

        var status = bus.ReadControllerStatusAsync(1);
        Assert.Equal((byte)AdcFunctionCode.ReadInputRegisters, (await transport.NextRequestAsync())[1]);
        transport.Receive(AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters,
            [14, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0]));
        Assert.True((await status).Status?.Ready);
    }

    [Fact]
    public async Task HCommUnknownSingleByteGraphReplyIsNotTreatedAsNoData()
    {
        using var transport = new HCommTransportStub(1);
        using var bus = new AdcBus(transport.Communication, 1);
        var graph = bus.RequestTorqueCurveAsync(1);
        await transport.NextRequestAsync();
        transport.Receive(AdcRtuFrame.Build(1, AdcFunctionCode.RequestTorqueCurve, [1, 1]));
        await Assert.ThrowsAsync<AdcUnexpectedResponseException>(() => graph);
    }

    [Fact]
    public async Task AdcGraphRequestsEachBlockAfterTheEquipmentFirstResponse()
    {
        using var transport = new HCommTransportStub(1);
        using var bus = new AdcBus(transport.Communication, 1);
        bus.Monitor.BeginTorqueCurveCapture();
        AdcTorqueCurve? curve = null;
        bus.Monitor.TorqueCurveReceived += received => curve = received;
        var graph = bus.RequestTorqueCurveAsync(1);
        var query = Convert.FromHexString("01C80077C0");
        Assert.Equal(query, await transport.NextRequestAsync());
        // Exact first response from COM9 on 2026-10-05 15:24:21.279: block 1 of 8.
        var first = Convert.FromHexString(
            "01C83E0801000100000001000100C8064C03200328035F0C01069F00000000000100010124011E012F0138012A0132014000DD00C5011C0156018A01A701AC019C1096");
        transport.Receive(first);
        var frames = new List<byte>(first);
        for (byte block = 2; block <= 8; block++)
        {
            // The controller sends one block per C8 request, rather than streaming all eight.
            Assert.Equal(query, await transport.NextRequestAsync());
            Assert.False(graph.IsCompleted);
            var words = Enumerable.Repeat(808, block == 8 ? 5 : 30).ToArray();
            var frame = GraphBlock(8, block, words, 1);
            transport.Receive(frame);
            frames.AddRange(frame);
        }
        Assert.Equal(frames.ToArray(), await graph);
        Assert.True(bus.IsOpen);
        Assert.NotNull(curve);
        Assert.Equal(200, curve.Torques.Length);
        Assert.Equal(2.92, curve.Torques[0]);
        Assert.Equal(8.08, curve.Torques[^1]);
        Assert.Equal(1612, curve.FasteningMilliseconds);
        Assert.Equal(612, curve.StartMilliseconds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdcGraphRequestDrainsEveryBlockBeforeTheNextCommand(bool cancelAfterFirst)
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        using var cancellation = new CancellationTokenSource();
        var graph = bus.RequestTorqueCurveAsync(0, cancellation.Token);
        await transport.NextRequestAsync();
        var first = GraphBlock(3, 1, [1, 0, 1, 1, 2, 10, 100, 90]);
        var middle = GraphBlock(3, 2, [1000, 0, 0, 0, 0, 1, 0, 10]);
        var last = GraphBlock(3, 3, [90]);
        transport.Receive(first);
        if (cancelAfterFirst)
            cancellation.Cancel();
        // Starting a new bolt during a refresh must still drain the old graph completely.
        bus.Monitor.BeginTorqueCurveCapture();
        var next = bus.WriteRegisterAsync(0, 4004, 1);
        Assert.Equal(AdcRtuFrame.Build(0, AdcFunctionCode.RequestTorqueCurve, [0]), await transport.NextRequestAsync());
        transport.Receive(middle);
        Assert.False(graph.IsCompleted);
        Assert.False(next.IsCompleted);
        Assert.Equal(AdcRtuFrame.Build(0, AdcFunctionCode.RequestTorqueCurve, [0]), await transport.NextRequestAsync());
        transport.Receive(last);
        if (cancelAfterFirst)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => graph);
        else
            Assert.Equal(first.Concat(middle).Concat(last).ToArray(), await graph);
        Assert.Null(bus.Monitor.TorqueCurveError);
        var write = await transport.NextRequestAsync();
        Assert.Equal((byte)AdcFunctionCode.WriteSingleRegister, write[1]);
        transport.Receive(write);
        await next;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdcGraphRestartDoesNotPublishAnotherCurveOrKeepRequestingTheFirstBlock(bool completeRestart)
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        bus.Monitor.BeginTorqueCurveCapture();
        AdcTorqueCurve? curve = null;
        bus.Monitor.TorqueCurveReceived += received => curve = received;
        var graph = bus.RequestTorqueCurveAsync(0);
        await transport.NextRequestAsync();
        var first = GraphBlock(2, 1, [1, 0, 1, 1, 2, 10, 100, 90]);
        transport.Receive(first);
        await transport.NextRequestAsync();
        transport.Receive(completeRestart
            ? GraphBlock(1, 1, [1, 0, 1, 1, 2, 10, 100, 90, 1000, 0, 0, 0, 0, 1, 0, 10, 90])
            : first);
        await Assert.ThrowsAsync<InvalidDataException>(() => graph);
        Assert.Null(curve);
        Assert.NotNull(bus.Monitor.TorqueCurveError);
        var write = bus.WriteRegisterAsync(0, 4004, 1);
        var request = await transport.NextRequestAsync();
        Assert.Equal((byte)AdcFunctionCode.WriteSingleRegister, request[1]);
        transport.Receive(request);
        await write;
        Assert.True(bus.IsOpen);
    }

    [Fact]
    public async Task CompletedBoltRequestsAFreshCurveEvenWhenThePreviousValuesMatch()
    {
        using var bus = new AdcControllerStub { SuppressTorqueCurve = true };
        bus.Open("Virtual", 115200);
        await bus.Monitor.StartAsync(1, CancellationToken.None);
        await bus.Monitor.SetTorqueCurveMonitoringAsync(true, CancellationToken.None);
        bus.Monitor.BeginTorqueCurveCapture();
        var controller = new BoltControllerData("Virtual", 1, 2, 250, 1, 1, 1000, 0, 0, 0, 2, 0, 0, 1, 0, null);
        var previous = new AdcTorqueCurve(System.Diagnostics.Stopwatch.GetTimestamp(), 5, [0, 1], 250, 1, 1, 2, 0);
        bus.Monitor.ReceiveTorqueCurve(previous);
        var waiting = bus.Monitor.ReadTorqueCurveAsync(controller, 1, 1_000, CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        Assert.True(await VirtualTestSupport.WaitUntilAsync(() => bus.GraphRequests == 2, TimeSpan.FromSeconds(1)));
        bus.Monitor.ReceiveTorqueCurve(previous);
        Assert.False(waiting.IsCompleted);
        var current = previous with { ReceivedAt = System.Diagnostics.Stopwatch.GetTimestamp(), Torques = [0, 0.5, 1] };
        bus.Monitor.ReceiveTorqueCurve(current);
        Assert.Same(current, await waiting);
    }

    [Fact]
    public void AdcGraphRejectsMissingBlocksAndDoesNotCombineDifferentBolts()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        bus.Monitor.BeginTorqueCurveCapture();
        AdcTorqueCurve? curve = null;
        bus.Monitor.TorqueCurveReceived += received => curve = received;
        var first = GraphBlock(2, 1, [1, 0, 1, 1, 2, 10, 100, 90]);
        var last = GraphBlock(2, 2, [1000, 0, 0, 0, 0, 1, 0, 10, 90]);
        transport.Receive(first);
        bus.Monitor.BeginTorqueCurveCapture();
        transport.Receive(last);
        Assert.Null(curve);
        Assert.Null(bus.Monitor.TorqueCurveError);
        transport.Receive(GraphBlock(3, 1, [1, 0, 1, 1, 2, 10, 100, 90]));
        transport.Receive(GraphBlock(3, 3, [10, 90]));
        Assert.NotNull(bus.Monitor.TorqueCurveError);
        transport.Receive(first);
        transport.Receive(last);
        Assert.NotNull(curve);
        Assert.Null(bus.Monitor.TorqueCurveError);

        bus.Monitor.BeginTorqueCurveCapture();
        curve = null;
        transport.Receive(GraphBlock(1, 1, [1, 0, 1, 1, 200, 1500, 100, 90, 1000, 0, 0, 0, 0, 1, 0, 10, 90]));
        Assert.Null(curve);
        Assert.NotNull(bus.Monitor.TorqueCurveError);
    }

    [Fact]
    public void AdcGraphUsesChannelTwoTorqueAndFullBufferTimeOffset()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        bus.Monitor.BeginTorqueCurveCapture();
        AdcTorqueCurve? curve = null;
        bus.Monitor.TorqueCurveReceived += received => curve = received;
        int[] words = [4, 1, 1, 1, 200, 1500, 100, 90, 1000, 0, 0, 0, 0, 1, 0,
            .. Enumerable.Range(0, 200).Select(index => index * 90), .. Enumerable.Repeat(90, 200)];
        for (byte block = 0; block < 5; block++)
            transport.Receive(GraphBlock(5, (byte)(block + 1), words.Skip(block * 100).Take(100).ToArray()));
        Assert.NotNull(curve);
        Assert.Equal(200, curve.Torques.Length);
        Assert.All(curve.Torques, torque => Assert.Equal(0.9, torque));
        Assert.Equal(Enumerable.Range(0, 200).Select(index => index * 90d), curve.Angles);
        Assert.Equal(500, curve.StartMilliseconds);
    }

    [Theory]
    [InlineData(AdcTorqueCurveSampling.Milliseconds5, 5, 50)]
    [InlineData(AdcTorqueCurveSampling.Milliseconds10, 10, 25)]
    [InlineData(AdcTorqueCurveSampling.Milliseconds15, 15, 17)]
    [InlineData(AdcTorqueCurveSampling.Milliseconds30, 30, 9)]
    public async Task VirtualGraphUsesTheConfiguredSampling(
        AdcTorqueCurveSampling sampling, int sampleMilliseconds, int sampleCount)
    {
        using var bus = new VirtualAdcBus();
        bus.Open("Virtual", 115200);
        await bus.Monitor.StartAsync(1, CancellationToken.None);
        AdcTorqueCurve? curve = null;
        bus.Monitor.TorqueCurveReceived += received => curve = received;
        await bus.Monitor.SetTorqueCurveMonitoringAsync(true, CancellationToken.None, sampling);

        Assert.NotNull(curve);
        Assert.Equal(sampleMilliseconds, curve.SampleMilliseconds);
        Assert.Equal(sampleCount, curve.Torques.Length);
        Assert.NotNull(curve.Angles);
        Assert.Equal(sampleCount, curve.Angles.Length);
        Assert.Equal(0, curve.StartMilliseconds);
    }

    [Theory]
    [InlineData(2479, 83, 0)]
    [InlineData(5990, 200, 0)]
    [InlineData(7500, 200, 1500)]
    public async Task AdcGraphThirtyMillisecondSamplingPreservesTheCollectedTimeRange(
        ushort fasteningMilliseconds, int sampleCount, int expectedStart)
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        bus.Monitor.BeginTorqueCurveCapture();
        AdcTorqueCurve? curve = null;
        bus.Monitor.TorqueCurveReceived += received => curve = received;
        int[] words = [1, 4, 4, 1, sampleCount, fasteningMilliseconds, 800, 809, 200, 0, 0, 0, 0, 1, 0,
            .. Enumerable.Range(0, sampleCount), .. Enumerable.Range(0, sampleCount).Select(index => index * 90)];
        var blocks = words.Chunk(100).ToArray();
        var request = bus.RequestTorqueCurveAsync(0);
        for (var block = 0; block < blocks.Length; block++)
        {
            await transport.NextRequestAsync();
            transport.Receive(GraphBlock((byte)blocks.Length, (byte)(block + 1), blocks[block]));
        }
        await request;

        Assert.NotNull(curve);
        Assert.Equal(30, curve.SampleMilliseconds);
        Assert.Equal(fasteningMilliseconds, curve.FasteningMilliseconds);
        Assert.Equal(sampleCount, curve.Torques.Length);
        Assert.Equal(0, curve.Torques[0]);
        Assert.Equal((sampleCount - 1) / 100.0, curve.Torques[^1]);
        Assert.Equal(Enumerable.Range(0, sampleCount).Select(index => index * 90d), curve.Angles);
        Assert.Equal(expectedStart, curve.StartMilliseconds);
    }

    [Fact]
    public void AdcGraphRejectsIncompleteAngleChannel()
    {
        Assert.Throws<InvalidDataException>(() => AdcTorqueCurve.FromRegisters(
            [1, 4, 4, 1, 2, 60, 800, 809, 200, 0, 0, 0, 0, 1, 0, 100, 809, 90], 1));
    }

    [Fact]
    public async Task HCommStatusStillCompletesAfterIgnoredGraphOutsideCapture()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        var status = bus.ReadControllerStatusAsync(0);
        await transport.NextRequestAsync();
        transport.Receive(AdcRtuFrame.Build(0, AdcFunctionCode.RequestTorqueCurve, [2, 0, 0]));
        transport.Receive(AdcRtuFrame.Build(0, AdcFunctionCode.ReadInputRegisters,
            [14, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0]));
        Assert.True((await status).Status?.Ready);
        Assert.Null(bus.Monitor.TorqueCurveError);
    }

    [Fact]
    public async Task HCommCrcAndLengthFailuresCannotBecomeFeedback()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        var status = bus.ReadControllerStatusAsync(0);
        var frame = AdcRtuFrame.Build(0, AdcFunctionCode.ReadInputRegisters, [2, 0, 1]);
        frame[^1] ^= 0xFF;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await transport.NextRequestAsync();
            transport.Receive(frame);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => status);
        status = bus.ReadControllerStatusAsync(0);
        await transport.NextRequestAsync();
        frame[^1] ^= 0xFF;
        transport.Receive(frame);
        var mismatch = await status;
        Assert.Null(mismatch.Status);
        Assert.Contains("reply mismatch", mismatch.Rejection);
    }

    [Fact]
    public async Task HCommForeignSlaveAndWrongWriteEchoCannotCompleteTheRequest()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        var read = bus.ReadRegistersAsync(0, AdcFunctionCode.ReadInputRegisters, 3200, 1);
        await transport.NextRequestAsync();
        transport.Receive(AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters, [2, 0, 1]));
        await Assert.ThrowsAsync<AdcUnexpectedResponseException>(() => read);
        var write = bus.WriteRegisterAsync(0, 4004, 1);
        await transport.NextRequestAsync();
        transport.Receive(AdcRtuFrame.Build(0, AdcFunctionCode.WriteSingleRegister, [0x0F, 0xA4, 0, 2]));
        await Assert.ThrowsAsync<AdcUnexpectedResponseException>(() => write);
    }

    [Fact]
    public async Task HCommRawCaptureRetainsUnparsedBytesWithoutTurningThemIntoFeedback()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        var capture = bus.CaptureDeviceInformationAsync(0, 50);
        await transport.NextRequestAsync();
        byte[] raw = [0, 0x11, 0, 0, 0]; // Deliberately invalid CRC, retained by the raw diagnostic.
        transport.Receive(raw);
        Assert.Equal(raw, await capture);
        Assert.Null(bus.Monitor.Sample?.Status);
    }

    [Fact]
    public async Task HCommCancellationDrainsTheRequestBeforeAnotherCommand()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        using var cancellation = new CancellationTokenSource();
        var first = bus.ReadRegistersAsync(0, AdcFunctionCode.ReadInputRegisters, 3200, 1, cancellation.Token);
        await transport.NextRequestAsync();
        cancellation.Cancel();
        var next = bus.ReadRegistersAsync(0, AdcFunctionCode.ReadInputRegisters, 3303, 1);
        Assert.False(first.IsCompleted);
        Assert.False(next.IsCompleted);
        transport.Receive(AdcRtuFrame.Build(0, AdcFunctionCode.ReadInputRegisters, [2, 0, 5]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(AdcRtuFrame.Build(0, AdcFunctionCode.ReadInputRegisters, [0x0C, 0xE7, 0, 1]),
            await transport.NextRequestAsync());
        transport.Receive(AdcRtuFrame.Build(0, AdcFunctionCode.ReadInputRegisters, [2, 0, 9]));
        Assert.Equal(new ushort[] { 9 }, await next);
    }

    [Fact]
    public async Task HCommTimeoutAndCloseReleasePendingCalls()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication, settings: new() { ReadAttempts = 2 });
        var status = bus.ReadControllerStatusAsync(0);
        var first = await transport.NextRequestAsync();
        Assert.Equal(first, await transport.NextRequestAsync());
        Assert.Null(bus.Monitor.Sample?.Status);
        Assert.Null(bus.Monitor.Sample?.Error);
        Assert.Contains("timeout", bus.Monitor.Sample?.Rejection);
        await Assert.ThrowsAsync<TimeoutException>(() => status);
        var read = bus.ReadDeviceInformationAsync(0);
        await transport.NextRequestAsync();
        bus.Close();
        await Assert.ThrowsAsync<IOException>(() => read);
        await Assert.ThrowsAsync<IOException>(() => bus.ReadRegistersAsync(
            0, AdcFunctionCode.ReadInputRegisters, (ushort)AdcStatusRegister.Preset, 7));
        Assert.False(bus.IsOpen);
        Assert.Null(bus.Monitor.Sample?.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StatusReadRecoveryClearsRejection(bool timeout)
    {
        using var transport = new HCommTransportStub(1);
        using var bus = new AdcBus(transport.Communication, 1, new() { ReadAttempts = 2 });
        await bus.Monitor.StartAsync(1, CancellationToken.None);
        var frame = AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters,
            [14, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        var request = await transport.NextRequestAsync();
        transport.Receive(frame);
        Assert.Equal(request, await transport.NextRequestAsync());
        if (!timeout)
        {
            var corrupt = (byte[])frame.Clone();
            corrupt[^1] ^= 0xFF;
            transport.Receive(corrupt);
        }
        Assert.Equal(request, await transport.NextRequestAsync());
        Assert.NotNull(bus.Monitor.Sample?.Rejection);
        transport.Receive(frame);
        // The following poll means the successful retry has been processed.
        Assert.Equal(request, await transport.NextRequestAsync());
        Assert.Null(bus.Monitor.Sample?.Rejection);
        Assert.Null(bus.Monitor.Sample?.Error);
        Assert.True(bus.Monitor.Sample?.Status?.Ready);
        bus.Close();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HCommUnsolicitedResultCannotConsumePendingRequest(bool write)
    {
        using var transport = new HCommTransportStub(1);
        using var bus = new AdcBus(transport.Communication, 1);
        Task pending = write ? bus.WriteRegisterAsync(1, 4101, 1)
            : bus.ReadRegistersAsync(1, AdcFunctionCode.ReadHoldingRegisters, 15, 1);
        var request = await transport.NextRequestAsync();
        transport.Receive(AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters,
            [28, 0, 2, 0, 100, 0, 1, 3, 32, 3, 32, 0, 200, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0]));
        Assert.False(pending.IsCompleted);
        transport.Receive(write ? request : AdcRtuFrame.Build(1, AdcFunctionCode.ReadHoldingRegisters, [2, 0, 100]));
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsolicitedResultDoesNotContaminateThePendingEmptyGraphReply(bool combined)
    {
        using var transport = new HCommTransportStub(1);
        using var bus = new AdcBus(transport.Communication, 1);
        var pending = bus.RequestTorqueCurveAsync(1);
        await transport.NextRequestAsync();
        var result = AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters,
            [28, 0, 2, 0, 100, 0, 1, 3, 32, 3, 32, 0, 200, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0]);
        var emptyGraph = Convert.FromHexString("01C8010081B6");
        transport.Receive(combined ? [.. result, .. emptyGraph] : result);
        Assert.False(pending.IsCompleted);
        transport.Receive(combined ? [] : emptyGraph);
        Assert.Equal(emptyGraph, await pending.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task UnsolicitedResultCannotRemoveOurRequestTimeout()
    {
        using var transport = new HCommTransportStub(1);
        using var bus = new AdcBus(transport.Communication, 1, new() { SdkCompletionTimeoutMilliseconds = 200 });
        var pending = bus.WriteRegisterAsync(1, 4101, 1);
        await transport.NextRequestAsync();
        transport.Receive(AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters,
            [28, 0, 2, 0, 100, 0, 1, 3, 32, 3, 32, 0, 200, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0]));
        await Assert.ThrowsAsync<TimeoutException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(bus.IsOpen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HCommReadinessResetAndFasteningOnlyWriteAlarmResetAfterIoPulse(bool rejectStatus)
    {
        using var transport = new HCommTransportStub(1);
        var settings = new HantasSettings { PresetSettleMilliseconds = 0 };
        using var bus = new AdcBus(transport.Communication, 1, settings);
        var io = new VirtualIoService(VirtualTestSupport.Outputs(), new());
        var head = new AdcBoltHead(bus, io, FasteningHead.Pickup, settings, 1, string.Empty, 0);
        Task<byte[]>? nextRequest = null;
        var feedStarted = false;
        var feedStopped = false;
        var rejectionSent = false;
        var resultReads = 0;
        var resetEdges = new List<bool>();
        var resetWritten = false;
        var statusAfterReset = false;
        io.OutputChanged += (output, value) =>
        {
            if (output == OutputIo.PickupBoltReset)
                resetEdges.Add(value);
        };
        async Task ServeUntilAsync(Task operation)
        {
            while (!operation.IsCompleted)
            {
                nextRequest ??= transport.NextRequestAsync();
                if (await Task.WhenAny(operation, nextRequest) == operation)
                    break;
                var request = await nextRequest;
                nextRequest = null;
                if (request[1] == (byte)AdcFunctionCode.WriteSingleRegister)
                {
                    Assert.Equal(new[] { true, false }, resetEdges);
                    Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
                    Assert.False(resetWritten);
                    Assert.Equal(AdcRtuFrame.Build(1, AdcFunctionCode.WriteSingleRegister, [0x0F, 0xA0, 0, 1]), request);
                    resetWritten = true;
                    transport.Receive(request);
                    continue;
                }
                Assert.Equal((byte)AdcFunctionCode.ReadInputRegisters, request[1]);
                var address = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(2));
                var count = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(4));
                ushort[] words;
                if (address == 3303)
                {
                    Assert.Equal(7, count);
                    statusAfterReset = resetWritten;
                    if (feedStarted && rejectStatus && !rejectionSent)
                    {
                        transport.Receive(Convert.FromHexString("0184030301"));
                        rejectionSent = true;
                        Assert.False(feedStopped);
                        Assert.True(io.GetOutput(OutputIo.PickupBoltStart));
                        continue;
                    }
                    var running = io.GetOutput(OutputIo.PickupBoltStart) && !feedStarted;
                    // Alarm 125 persists through the I/O pulse until the serial reset.
                    words = resetWritten
                        ? [1, 0, 0, (ushort)(running ? 0 : 1), (ushort)(running ? 1 : 0), 0, 0]
                        : [1, 0, 0, 0, 0, 125, 0];
                }
                else
                {
                    Assert.Equal(3200, address);
                    Assert.True(count is 1 or 14);
                    if (count == 14)
                    {
                        Assert.True(feedStopped); // RUN OFF has already stopped Z before reading the result.
                        resultReads++;
                    }
                    words = count == 1 ? [1]
                        : [(ushort)(feedStarted ? 2 : 1), 580, 1, 800, 808, 1000, 360, 0, 0, 1, 0, 0, 1, 0];
                }
                var payload = new byte[1 + words.Length * 2];
                payload[0] = checked((byte)(words.Length * 2));
                for (var index = 0; index < words.Length; index++)
                    BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(1 + index * 2), words[index]);
                transport.Receive(AdcRtuFrame.Build(1, AdcFunctionCode.ReadInputRegisters, payload));
            }
            await operation;
        }
        await ServeUntilAsync(Assert.ThrowsAsync<InvalidOperationException>(() => head.CheckReadyAsync()));
        Assert.Equal((ushort)125, head.Monitor.Sample?.Status?.Alarm);
        await ServeUntilAsync(head.ResetAsync());
        Assert.Equal(new[] { true, false }, resetEdges);
        Assert.True(statusAfterReset);
        await ServeUntilAsync(head.SelectPresetAsync(1));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var cycle = head.TightenAsync(stop.Token, async token =>
        {
            feedStarted = true;
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { feedStopped = true; }
        });
        await ServeUntilAsync(cycle);
        var result = await cycle;
        Assert.True(result.Success, result.Error);
        Assert.Equal(8.08, result.Torque);
        Assert.Equal(1, resultReads);
        Assert.Equal(rejectStatus, rejectionSent);
        Assert.True(feedStopped);
        Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HCommWriteAndGraphTimeoutsAreNotRetried(bool write)
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        var operation = write ? bus.WriteRegisterAsync(0, 4101, 1) : bus.RequestTorqueCurveAsync(0);
        await transport.NextRequestAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => operation.WaitAsync(TimeSpan.FromSeconds(2)));
        var info = bus.ReadDeviceInformationAsync(0);
        Assert.Equal(AdcRtuFrame.Build(0, AdcFunctionCode.RequestDeviceInformation, []), await transport.NextRequestAsync());
        transport.Receive(AdcRtuFrame.Build(0, AdcFunctionCode.RequestDeviceInformation, [2, 0x12, 0x34]));
        Assert.Equal(new byte[] { 0x12, 0x34 }, await info);
    }

    [Fact]
    public void HCommConnectionCannotChangePortBaudOrSlaveWhileOpen()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication);
        bus.Open(string.Empty, 0, 0);
        Assert.Throws<InvalidOperationException>(() => bus.Open("COM3", 0, 0));
        Assert.Throws<InvalidOperationException>(() => bus.Open(string.Empty, 19200, 0));
        Assert.Throws<InvalidOperationException>(() => bus.Open(string.Empty, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => bus.Open(string.Empty, 0, 16));
    }

    [Fact]
    public async Task TorqueMonitoringOnlyReturnsTheCurrentMatchingCurve()
    {
        using var bus = new AdcControllerStub();
        bus.Open("Virtual", 115200);
        await bus.Monitor.StartAsync(1, CancellationToken.None);
        await bus.Monitor.SetTorqueCurveMonitoringAsync(true, CancellationToken.None);
        Assert.Equal(new (ushort, ushort)[] { (4101, 1), (4102, 4), (4103, 4), (4104, 1) }, bus.RegisterWrites);
        Assert.Equal(1, bus.GraphRequests);
        Assert.Null(bus.Monitor.TorqueCurveError);
        var controller = new BoltControllerData("Virtual", 1, 2, 250, 1, 1, 1000, 0, 0, 0, 2, 0, 0, 1, 0, null);
        var after = System.Diagnostics.Stopwatch.GetTimestamp();
        bus.Monitor.ReceiveTorqueCurve(new(after - 1, 5, [0, 1], 250, 1, 1, 2, 0));
        var waiting = bus.Monitor.ReadTorqueCurveAsync(controller, 1, 1_000, CancellationToken.None);
        Assert.True(await VirtualTestSupport.WaitUntilAsync(() => bus.GraphRequests >= 2, TimeSpan.FromSeconds(1)));
        bus.Monitor.ReceiveTorqueCurve(new(System.Diagnostics.Stopwatch.GetTimestamp(), 5, [0, 1], 250, 1, 1, 1, 0));
        Assert.False(waiting.IsCompleted);
        var expected = new AdcTorqueCurve(System.Diagnostics.Stopwatch.GetTimestamp(), 5, [0, 0.5, 1], 250, 1, 1, 2, 0);
        bus.Monitor.ReceiveTorqueCurve(expected);
        Assert.Same(expected, await waiting);
        var requests = bus.GraphRequests;
        await bus.Monitor.SetTorqueCurveMonitoringAsync(false, CancellationToken.None);
        Assert.False(bus.Monitor.IsTorqueCurveMonitoringRequested);
        Assert.Equal(requests, bus.GraphRequests);
        Assert.Equal(2, requests);
        Assert.Equal(4, bus.RegisterWrites.Count);
        Assert.Null(bus.Monitor.TorqueCurveError);
    }

    [Fact]
    public async Task TorqueGraphRequestFailureDoesNotReplaceControllerStatus()
    {
        using var bus = new AdcControllerStub();
        bus.Open("Virtual", 115200);
        await bus.Monitor.StartAsync(1, CancellationToken.None);
        await bus.Monitor.SetTorqueCurveMonitoringAsync(true, CancellationToken.None);
        var failure = new TimeoutException("Graph reply missing.");
        bus.GraphRequestFailure = failure;
        var controller = new BoltControllerData("Virtual", 1, 2, 250, 1, 1, 1000, 0, 0, 0, 2, 0, 0, 1, 0, null);
        Assert.Same(failure, await Assert.ThrowsAsync<TimeoutException>(() =>
            bus.Monitor.ReadTorqueCurveAsync(controller, 1, 1_000, CancellationToken.None)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var status = await bus.Monitor.WaitForSampleAsync(System.Diagnostics.Stopwatch.GetTimestamp(), timeout.Token);
        Assert.True(status.Ready);
        Assert.Null(bus.Monitor.Sample!.Error);
        Assert.Equal(2, bus.GraphRequests);
    }

    [Fact]
    public async Task SdkCompletionTimeoutUsesTheConfiguredWaitAndClosesTheConnection()
    {
        using var transport = new HCommTransportStub();
        using var bus = new AdcBus(transport.Communication, settings: new() { SdkCompletionTimeoutMilliseconds = 200 });
        var waiting = bus.ReadDeviceInformationAsync(0);
        await transport.NextRequestAsync();
        var failure = await Assert.ThrowsAsync<TimeoutException>(() => waiting);
        Assert.Contains("connection closed", failure.Message);
        Assert.False(bus.IsOpen);
        Assert.Null(bus.Monitor.Sample?.Status);
    }

    [Theory]
    [InlineData(75, false)]
    [InlineData(2_000, true)]
    public async Task TorqueCurveMatchingWaitUsesTheConfiguredTimeout(int timeoutMilliseconds, bool receiveCurve)
    {
        using var bus = new AdcControllerStub { SuppressTorqueCurve = true };
        bus.Open("Virtual", 115200);
        await bus.Monitor.StartAsync(1, CancellationToken.None);
        var controller = new BoltControllerData("Virtual", 1, 2, 250, 1, 1, 1000, 0, 0, 0, 2, 0, 0, 1, 0, null);
        var waiting = bus.Monitor.ReadTorqueCurveAsync(controller, 1, timeoutMilliseconds, CancellationToken.None);
        Assert.True(await VirtualTestSupport.WaitUntilAsync(() => bus.GraphRequests == 1, TimeSpan.FromSeconds(1)));
        if (receiveCurve)
        {
            // This matching result arrives after the former fixed one-second deadline.
            await Task.Delay(1_100);
            var curve = new AdcTorqueCurve(System.Diagnostics.Stopwatch.GetTimestamp(), 5, [0, 1], 250, 1, 1, 2, 0);
            bus.Monitor.ReceiveTorqueCurve(curve);
            Assert.Same(curve, await waiting);
        }
        else
        {
            await Assert.ThrowsAsync<TimeoutException>(() => waiting.WaitAsync(TimeSpan.FromMilliseconds(500)));
            Assert.True(waiting.IsFaulted);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task TorqueRequestPreservesOtherFailuresWithoutRegisterCleanup(int failureKind)
    {
        Exception failure = failureKind switch
        {
            0 => new IOException("Port disconnected."),
            _ => new TimeoutException("Graph reply missing."),
        };
        using var bus = new AdcControllerStub { GraphRequestFailure = failure };
        bus.Open("Virtual", 115200);
        await bus.Monitor.StartAsync(1, CancellationToken.None);
        Assert.Same(failure, await Record.ExceptionAsync(
            () => bus.Monitor.SetTorqueCurveMonitoringAsync(true, CancellationToken.None)));
        Assert.Null(bus.Monitor.TorqueCurveError);
        Assert.True(bus.Monitor.IsTorqueCurveMonitoringRequested);
        await bus.Monitor.SetTorqueCurveMonitoringAsync(false, CancellationToken.None);
        Assert.Equal(4, bus.RegisterWrites.Count);
        Assert.Equal(1, bus.GraphRequests);
        Assert.False(bus.Monitor.IsTorqueCurveMonitoringRequested);
    }

    [Fact]
    public async Task GraphCleanupAfterMonitorStopsPreservesTheOriginalError()
    {
        using var bus = new AdcControllerStub();
        bus.Open("Virtual", 115200);
        await bus.Monitor.StartAsync(1, CancellationToken.None);
        await bus.Monitor.SetTorqueCurveMonitoringAsync(true, CancellationToken.None);
        bus.Monitor.BeginTorqueCurveCapture();
        bus.Monitor.Stop();
        var failure = bus.Monitor.Sample!.Error;
        Assert.NotNull(failure);
        await bus.Monitor.SetTorqueCurveMonitoringAsync(false, CancellationToken.None);
        Assert.Same(failure, bus.Monitor.Sample?.Error);
        Assert.False(bus.Monitor.IsTorqueCurveMonitoringRequested);
        Assert.Equal(0, bus.Monitor.TorqueCurveCaptureStartedAt);
        Assert.Equal(4, bus.RegisterWrites.Count);
        Assert.Equal(1, bus.GraphRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiagnosticStopAttemptsOffWhenPendingQueryFailsAndCloseRetainsErrors(bool failStop)
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var machine = services.GetRequiredService<MachineController>();
        await machine.InitializeAsync();
        var io = new VirtualIoService(VirtualTestSupport.Outputs(), new());
        var status = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryError = new IOException("Result query failed.");
        using var bus = new AdcControllerStub
        {
            SuppressCompletion = true,
            StatusReadBarrier = status.Task,
            NextResultReadFailure = queryError,
        };
        bus.BindIo(io, FasteningHead.Pickup);
        using var otherBus = new VirtualAdcBus();
        using var diagnostics = new AdcProtocolViewModel(
            bus, otherBus, io, services.GetRequiredService<MachineSettings>().Hantas,
            machine, services.GetRequiredService<MachineState>());
        var context = new VirtualTestSupport.PausedSynchronizationContext();
        Task? reading = null;
        Task? stopping = null;
        try
        {
            diagnostics.SelectedPort = bus.PortName;
            await diagnostics.ToggleConnectionCommand.ExecuteAsync(null);
            var statusRead = bus.Monitor.WaitForSampleAsync(System.Diagnostics.Stopwatch.GetTimestamp(), CancellationToken.None);
            await VirtualTestSupport.WaitUntilAsync(() => bus.StatusReads > 0);
            io.SetOutput(OutputIo.PickupBoltStart, true);
            if (failStop)
                bus.StopWriteFailure = new IOException("START OFF failed.");
            var previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                reading = diagnostics.ReadResultCommand.ExecuteAsync(null);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
            status.SetResult();
            await statusRead;
            await VirtualTestSupport.WaitUntilAsync(() => context.HasPending);
            stopping = diagnostics.StopCommand.ExecuteAsync(null);
            var closing = diagnostics.TryCloseAsync();
            context.Release();

            Assert.Same(queryError, await Assert.ThrowsAsync<IOException>(() => reading));
            var failure = await Record.ExceptionAsync(() => stopping.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(await closing.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(1, bus.StopWrites);
            Assert.Contains(queryError.Message, diagnostics.CloseError);
            if (failStop)
            {
                var errors = Assert.IsType<AggregateException>(failure).Flatten().InnerExceptions;
                Assert.Contains(queryError, errors);
                Assert.Contains(bus.StopWriteFailure!, errors);
                Assert.Contains(bus.StopWriteFailure!.Message, diagnostics.CloseError);
            }
            else
            {
                Assert.Same(queryError, failure);
                Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
            }
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        }
        finally
        {
            status.TrySetResult();
            context.Release();
            if (reading is not null)
                await Record.ExceptionAsync(() => reading.WaitAsync(TimeSpan.FromSeconds(2)));
            if (stopping is not null)
                await Record.ExceptionAsync(() => stopping.WaitAsync(TimeSpan.FromSeconds(2)));
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task InvalidDiagnosticSlaveDoesNotOpenPortAndCanBeCorrected()
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var machine = services.GetRequiredService<MachineController>();
        await machine.InitializeAsync();
        using var pickup = new VirtualAdcBus();
        using var shooting = new VirtualAdcBus();
        using var diagnostics = new AdcProtocolViewModel(
            pickup, shooting, services.GetRequiredService<IIoService>(),
            services.GetRequiredService<MachineSettings>().Hantas, machine,
            services.GetRequiredService<MachineState>());
        try
        {
            diagnostics.SelectedPort = "Virtual";
            diagnostics.SlaveText = "256";
            await diagnostics.ToggleConnectionCommand.ExecuteAsync(null);
            Assert.False(pickup.IsOpen);
            Assert.Equal(UiText.Get("Slave must be 0–15."), diagnostics.ConnectionStatus);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);

            diagnostics.SlaveText = "1";
            await diagnostics.ToggleConnectionCommand.ExecuteAsync(null);
            Assert.True(pickup.IsOpen);
            await diagnostics.ExecuteRegisterCommand.ExecuteAsync(null);
            Assert.Contains(" = ", diagnostics.RegisterResult);
            var transmissions = new System.Collections.Concurrent.ConcurrentQueue<byte[]>();
            pickup.FrameTransferred += (direction, frame) =>
            {
                if (direction == AdcFrameDirection.Transmit)
                    transmissions.Enqueue(frame);
            };
            diagnostics.RegisterAccess = AdcFunctionCode.RequestTorqueCurve;
            diagnostics.AddressText = "";
            await diagnostics.ExecuteRegisterCommand.ExecuteAsync(null);
            Assert.Contains(transmissions, frame => frame.SequenceEqual(new byte[] { 1, 0xC8, 0, 0x77, 0xC0 }));
            Assert.StartsWith("01C802", diagnostics.RegisterResult);
            await diagnostics.ToggleConnectionCommand.ExecuteAsync(null);
            Assert.False(pickup.IsOpen);
        }
        finally
        {
            await diagnostics.ShutdownAsync();
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task SeparateAdcPortsKeepSameAddressResultsAndDisconnectionsIndependent()
    {
        var settings = new MachineSettings
        {
            Hantas = new()
            {
                PickupPortName = "COM4", PickupBaudRate = 19200, PickupSlaveAddress = 1,
                ShootingPortName = "COM5", ShootingBaudRate = 38400, ShootingSlaveAddress = 1,
            },
        };
        await using var services = new ServiceCollection()
            .AddSingleton(VirtualTestSupport.OpenMachineStore())
            .AddVirtualApplication(settings)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        var pickupBus = services.GetRequiredKeyedService<IAdcBus>(FasteningHead.Pickup);
        var shootingBus = services.GetRequiredKeyedService<IAdcBus>(FasteningHead.Shooting);
        var pickup = services.GetRequiredKeyedService<IBoltHead>(FasteningHead.Pickup);
        var shooting = services.GetRequiredKeyedService<IBoltHead>(FasteningHead.Shooting);
        Assert.NotSame(pickupBus, shootingBus);
        Assert.Null(services.GetService<IAdcBus>());

        await Task.WhenAll(pickup.CheckReadyAsync(), shooting.CheckReadyAsync());
        Assert.Equal("COM4", pickupBus.PortName);
        Assert.Equal(19200, pickupBus.BaudRate);
        Assert.Equal("COM5", shootingBus.PortName);
        Assert.Equal(38400, shootingBus.BaudRate);
        await Task.WhenAll(pickup.SelectPresetAsync(2), shooting.SelectPresetAsync(3));
        ((VirtualAdcBus)pickupBus).SetNextFasteningResult(1, AdcEventStatus.FasteningNg);
        var results = await Task.WhenAll(pickup.TightenAsync(), shooting.TightenAsync());
        Assert.False(results[0].Success);
        Assert.True(results[1].Success);
        Assert.Equal((ushort)2, (await pickupBus.ReadFasteningResultAsync(1)).Preset);
        Assert.Equal((ushort)3, (await shootingBus.ReadFasteningResultAsync(1)).Preset);

        pickupBus.Close();
        Assert.False(pickupBus.IsOpen);
        Assert.True(shootingBus.IsOpen);
        await shooting.CheckReadyAsync();
        Assert.Equal("COM5", shootingBus.PortName);
    }

    [Fact]
    public void SeparateAdcSettingsPreserveTheExistingPortOnlyForPickup()
    {
        var settings = JsonSerializer.Deserialize<HantasSettings>(
            """{"PortName":"COM4","BaudRate":19200,"PickupSlaveAddress":2,"ShootingSlaveAddress":3}""")!;
        Assert.Equal("COM4", settings.PickupPortName);
        Assert.Equal(19200, settings.PickupBaudRate);
        Assert.Empty(settings.ShootingPortName);
        Assert.Equal((byte)2, settings.PickupSlaveAddress);
        Assert.Equal((byte)3, settings.ShootingSlaveAddress);
        Assert.Equal(1_000, settings.ResponseTimeoutMilliseconds);
        Assert.Equal(3_000, settings.SdkCompletionTimeoutMilliseconds);
        Assert.Equal(200, settings.PresetSettleMilliseconds);
        Assert.Equal(3, settings.ReadAttempts);
        settings.ShootingPortName = "COM5";
        settings.ShootingBaudRate = 38400;
        settings.ShootingSlaveAddress = 2;
        settings.ResponseTimeoutMilliseconds = 250;
        settings.SdkCompletionTimeoutMilliseconds = 4_000;
        settings.PresetSettleMilliseconds = 400;
        settings.ReadAttempts = 2;

        var reloaded = JsonSerializer.Deserialize<HantasSettings>(JsonSerializer.Serialize(settings))!;

        Assert.Equal("COM4", reloaded.PickupPortName);
        Assert.Equal(19200, reloaded.PickupBaudRate);
        Assert.Equal("COM5", reloaded.ShootingPortName);
        Assert.Equal(38400, reloaded.ShootingBaudRate);
        Assert.Equal(reloaded.PickupSlaveAddress, reloaded.ShootingSlaveAddress);
        Assert.Equal(250, reloaded.ResponseTimeoutMilliseconds);
        Assert.Equal(4_000, reloaded.SdkCompletionTimeoutMilliseconds);
        Assert.Equal(400, reloaded.PresetSettleMilliseconds);
        settings.PresetSettleMilliseconds = 0;
        Assert.Equal(0, JsonSerializer.Deserialize<HantasSettings>(JsonSerializer.Serialize(settings))!.PresetSettleMilliseconds);
        Assert.Equal(2, reloaded.ReadAttempts);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.ReadAttempts = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.SdkCompletionTimeoutMilliseconds = 0);
    }

}
