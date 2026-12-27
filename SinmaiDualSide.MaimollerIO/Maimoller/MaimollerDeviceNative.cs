// Derived from AquaMai MaimollerIO (Copyright 2024 MuNET Team, Apache-2.0);
// modified by violetc (2026) for SinmaiDualSide seat isolation and non-blocking CancelIoEx shutdown.

using System.Diagnostics;
using HidLibrary;
using MelonLoader;
using UnityEngine;

namespace SinmaiDualSide.MaimollerIO;

internal sealed class MaimollerDeviceNative : IMaimollerDevice
{
    private const int Vid = 0x0E8F;
    private const int Pid = 0x1224;
    private const int ButtonBitOffset = 34;
    private const int SystemBitOffset = 42;
    private const ulong TouchMask = (1UL << 34) - 1;
    private const int ReportLength = 64;
    private const int ReconnectIntervalMSec = 500;

    private readonly MaimollerInputLatch _inputLatch = new();
    private readonly byte[] _lastSentReport = new byte[ReportLength];
    private readonly MaimollerLedManager _ledManager;
    private readonly MaimollerOutputReport _output = new();
    private readonly int _player;
    private readonly byte[] _reportBuffer = new byte[ReportLength];

    private volatile bool _closed;
    private volatile bool _connected;
    private volatile HidDevice _device;
    private bool _forceNextWrite = true;
    private volatile bool _hidThreadRunning;
    private long _lastWriteTick;
    private byte[] _readBuffer;

    internal MaimollerDeviceNative(int player)
    {
        _player = player;
        _ledManager = new MaimollerLedManager(_output);
    }

    public void Open()
    {
        if (_hidThreadRunning) throw new InvalidOperationException($"MaimollerDevice {_player + 1}P already opened");
        if (!TryConnectDevice()) MelonLogger.Warning($"[MaimollerIO] {_player + 1}P device not found, retrying");

        _hidThreadRunning = true;
        new Thread(HidInputThread)
        {
            IsBackground = true,
            Name = $"MaimollerIO-{_player + 1}P"
        }.Start();
    }

    public void Close()
    {
        _closed = true;
        _hidThreadRunning = false;
        _connected = false;
        var device = _device;
        if (device != null) MaimollerHidRaw.CancelRead(device);
    }

    public void Update()
    {
        if (_closed || !_hidThreadRunning || !DualSideApi.OwnsSeat(_player)) return;
        WriteOutputReport();
    }

    private void HidInputThread()
    {
        while (_hidThreadRunning)
        {
            while (_hidThreadRunning && !IsDeviceConnected())
            {
                Thread.Sleep(ReconnectIntervalMSec);
                TryConnectDevice();
            }
            if (!_hidThreadRunning) break;

            var device = _device;
            var buffer = _readBuffer;
            if (device == null || buffer == null) continue;

            try
            {
                if (!MaimollerHidRaw.Read(device, buffer, out var bytesRead) || bytesRead < 8)
                {
                    DisconnectDevice();
                    continue;
                }

                ulong state = 0;
                state |= buffer[1];
                state |= (ulong)buffer[2] << 8;
                state |= (ulong)(buffer[3] & 0x03) << 16;
                state |= (ulong)buffer[4] << 18;
                state |= (ulong)buffer[5] << 26;
                state |= (ulong)buffer[6] << 34;
                state |= (ulong)(buffer[7] & 0x0F) << 42;
                _inputLatch.Update(state);
            }
            catch
            {
                DisconnectDevice();
            }
        }
    }

    private void WriteOutputReport()
    {
        if (_closed) return;
        var device = _device;
        if (device == null || !_connected) return;

        try
        {
            _reportBuffer[0] = 1;
            Array.Copy(_output.ButtonColors, 0, _reportBuffer, 1, _output.ButtonColors.Length);
            _reportBuffer[25] = _output.CircleBrightness;
            _reportBuffer[26] = _output.BodyBrightness;
            _reportBuffer[27] = _output.SideBrightness;
            Array.Copy(_output.BillboardColor, 0, _reportBuffer, 28, _output.BillboardColor.Length);
            _reportBuffer[31] = _output.Indicators;

            if (!_forceNextWrite && _reportBuffer.SequenceEqual(_lastSentReport) && Stopwatch.GetTimestamp() - _lastWriteTick < Stopwatch.Frequency / 2)
                return;

            MaimollerHidRaw.Write(device, _reportBuffer);
            Array.Copy(_reportBuffer, _lastSentReport, ReportLength);
            _lastWriteTick = Stopwatch.GetTimestamp();
            _forceNextWrite = false;
        }
        catch
        {
            DisconnectDevice();
        }
    }

    public bool IsButtonPressed(int buttonIndex1To8) =>
        buttonIndex1To8 is >= 1 and <= 8 && _inputLatch.ReadBit(ButtonBitOffset + buttonIndex1To8 - 1);

    public bool IsSystemButtonPressed(MaimollerSystemButton button) =>
        _inputLatch.ReadBit(SystemBitOffset + (int)button);

    public ulong GetTouchState() => _inputLatch.ReadBits(TouchMask);

    private bool TryConnectDevice()
    {
        if (_closed) return false;
        var devices = HidDevices.Enumerate(Vid, Pid)
            .Where(device => device.DevicePath.Contains("&mi_00#"))
            .ToArray();

        foreach (var device in devices)
        {
            try { device.OpenDevice(); }
            catch { continue; }

            if (!device.ReadFeatureData(out var featureData, 1) || featureData == null || featureData.Length <= 32)
            {
                MelonLogger.Warning($"[MaimollerIO] {_player + 1}P feature report read failed: {device.DevicePath}");
                device.CloseDevice();
                continue;
            }

            var devicePlayer = featureData[4] == 2 ? 1 : 0;
            if (devicePlayer != _player)
            {
                device.CloseDevice();
                continue;
            }

            _device = device;
            _readBuffer = new byte[Math.Max(ReportLength, (int)device.Capabilities.InputReportByteLength)];
            _connected = true;
            _forceNextWrite = true;
            if (DualSideApi.OwnsSeat(_player)) WriteOutputReport();
            MelonLogger.Msg($"[MaimollerIO] {_player + 1}P Connect");
            return true;
        }
        return false;
    }

    private bool IsDeviceConnected() => _device != null && _connected;

    private void DisconnectDevice()
    {
        if (_device == null) return;
        try { _device.CloseDevice(); }
        catch { /* ignore */ }
        _connected = false;
        _device = null;
        _readBuffer = null;
        _inputLatch.Clear();
        _forceNextWrite = true;
        MelonLogger.Msg($"[MaimollerIO] {_player + 1}P Disconnect");
    }

    public void LedPreExecute() => _ledManager.PreExecute();
    public void SetButtonColor(int index, Color32 color) => _ledManager.SetButtonColor(index, color);
    public void SetButtonColorFade(int index, Color32 color, long duration) => _ledManager.SetButtonColorFade(index, color, duration);
    public void SetBodyIntensity(int index, byte intensity) => _ledManager.SetBodyIntensity(index, intensity);
    public void SetBillboardColor(Color32 color) => _ledManager.SetBillboardColor(color);
    public void ForceLedRefresh() => _forceNextWrite = true;
    public void ClearInputLatch() => _inputLatch.Clear();
}