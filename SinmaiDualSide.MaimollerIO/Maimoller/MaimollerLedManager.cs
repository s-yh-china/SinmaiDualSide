// Derived from AquaMai MaimollerIO (Copyright 2024 MuNET Team, Apache-2.0);
// modified by violetc (2026).

using Manager;
using UnityEngine;

namespace SinmaiDualSide.MaimollerIO;

internal sealed class MaimollerLedManager
{
    private const int ButtonCount = 8;
    private readonly ButtonLed[] _buttons;
    private readonly MaimollerOutputReport _output;

    internal MaimollerLedManager(MaimollerOutputReport output)
    {
        _output = output;
        _buttons = new ButtonLed[ButtonCount];
        for (var i = 0; i < ButtonCount; i++) _buttons[i] = new ButtonLed();
    }

    internal void PreExecute()
    {
        var gameMSec = GameManager.GetGameMSec();
        for (var i = 0; i < ButtonCount; i++)
        {
            var led = _buttons[i];
            if (led.Begin + led.Duration < gameMSec)
            {
                if (led.Begin != 0L) SetButtonColor(i, led.Color);
                continue;
            }
            var t = 1f * (gameMSec - led.Begin) / led.Duration;
            led.Color = Color32.Lerp(led.From, led.To, t);
            SetButtonColor(i, led.Color.r, led.Color.g, led.Color.b);
        }
    }

    internal void SetButtonColor(int index, Color32 color)
    {
        var count = index >= 0 ? 1 : ButtonCount;
        if (index < 0) index = 0;
        while (count-- > 0)
        {
            _buttons[index].Color = color;
            _buttons[index].Duration = 0L;
            _buttons[index].Begin = 0L;
            SetButtonColor(index, color.r, color.g, color.b);
            index++;
        }
    }

    internal void SetButtonColorFade(int index, Color32 color, long duration)
    {
        if (duration == 0L)
        {
            SetButtonColor(index, color);
            return;
        }
        var gameMSec = GameManager.GetGameMSec();
        var count = index >= 0 ? 1 : ButtonCount;
        if (index < 0) index = 0;
        while (count-- > 0)
        {
            var led = _buttons[index];
            led.From = led.Color;
            led.To = color;
            led.Begin = gameMSec;
            led.Duration = duration;
            index++;
        }
    }

    internal void SetBodyIntensity(int index, byte intensity)
    {
        if (index is 8 or < 0) _output.BodyBrightness = intensity;
        if (index is 9 or < 0) _output.CircleBrightness = intensity;
        if (index is 10 or < 0) _output.SideBrightness = intensity;
    }

    internal void SetBillboardColor(Color32 color)
    {
        _output.BillboardColor[0] = color.r;
        _output.BillboardColor[1] = color.g;
        _output.BillboardColor[2] = color.b;
    }

    private void SetButtonColor(int index, byte r, byte g, byte b)
    {
        var offset = index * 3;
        _output.ButtonColors[offset] = r;
        _output.ButtonColors[offset + 1] = g;
        _output.ButtonColors[offset + 2] = b;
    }

    private sealed class ButtonLed
    {
        internal long Begin;
        internal Color32 Color;
        internal long Duration;
        internal Color32 From;
        internal Color32 To;
    }
}