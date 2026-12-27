// Derived from AquaMai MaimollerIO (Copyright 2024 MuNET Team, Apache-2.0);
// modified by violetc (2026) for SinmaiDualSide seat isolation.

using UnityEngine;

namespace SinmaiDualSide.MaimollerIO;

internal enum MaimollerSystemButton
{
    Coin = 0,
    Service = 1,
    Test = 2,
    Select = 3
}

internal interface IMaimollerDevice
{
    void Open();
    void Close();
    void Update();
    bool IsButtonPressed(int buttonIndex1To8);
    bool IsSystemButtonPressed(MaimollerSystemButton button);
    ulong GetTouchState();
    void LedPreExecute();
    void SetButtonColor(int index, Color32 color);
    void SetButtonColorFade(int index, Color32 color, long duration);
    void SetBodyIntensity(int index, byte intensity);
    void SetBillboardColor(Color32 color);
    void ForceLedRefresh();
    void ClearInputLatch();
}