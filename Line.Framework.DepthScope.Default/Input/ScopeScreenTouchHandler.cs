using System.Numerics;
using Line.Framework.DepthScope.Input;
using Line.Framework.DepthScope.Objects;
using Line.Framework.DepthScope.Scene;
using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.DepthScope.Input;

/// <summary>
/// 把 Scope 上的触摸命中（UV）换算成内部 2D UI 的触摸事件，
/// 派发进 <see cref="ScopeScreen"/> 的 UI 子树。
/// </summary>
public sealed class ScopeScreenTouchHandler : ScopeTouchHandler
{
    private readonly ScopeScreen screen;
    private readonly Dictionary<int, Vector2> lastUi = [];

    public ScopeScreenTouchHandler(ScopeInputManager manager, ScopeScreen screen)
        : base(manager)
    {
        this.screen = screen ?? throw new ArgumentNullException(nameof(screen));

        HitDown += (_, finger, h) =>
        {
            Vector2 p = ToUi(h);
            lastUi[finger] = p;
            screen.SetPointer(true, h.UV);
            Dispatch(new TouchEvent(null, TimeSpan.Zero, finger, TouchPhase.Began, p, Vector2.Zero, 1f, true));
        };

        HitMove += (_, finger, h) =>
        {
            Vector2 p = ToUi(h);
            Vector2 prev = lastUi.TryGetValue(finger, out var prevPos) ? prevPos : p;
            lastUi[finger] = p;
            screen.SetPointer(true, h.UV);
            Dispatch(new TouchEvent(null, TimeSpan.Zero, finger, TouchPhase.Moved, p, p - prev, 1f, true));
        };

        HitUp += (_, finger, h) =>
        {
            Vector2 p = lastUi.TryGetValue(finger, out var prev) ? prev : ToUi(h);
            lastUi.Remove(finger);
            screen.SetPointer(false, screen.PointerUV);
            Dispatch(new TouchEvent(null, TimeSpan.Zero, finger, TouchPhase.Ended, p, Vector2.Zero, 1f, true));
        };
    }

    private Vector2 ToUi(ScopeHit hit)
    {
        Vector2 res = screen.LastResolution;
        return new Vector2(hit.UV.X * res.X, hit.UV.Y * res.Y);
    }

    private void Dispatch(IWindowEvent evt) => screen.Root?.Input?.UIManager?.Dispatch(evt);
}
