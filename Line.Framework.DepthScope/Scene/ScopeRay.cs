using System.Numerics;

namespace Line.Framework.DepthScope.Scene;

/// <summary>世界空间射线（<see cref="Direction"/> 已归一化）。</summary>
/// <param name="Origin">起点（相机近平面上的反投影点）</param>
/// <param name="Direction">方向（单位向量）</param>
public readonly record struct ScopeRay(Vector3d Origin, Vector3d Direction)
{
    /// <summary>沿射线走 <paramref name="distance"/> 的点。</summary>
    public Vector3d PointAt(double distance) => Origin + Direction * distance;
}

/// <summary>
/// 一次拾取命中。
/// <para>
/// <see cref="Distance"/> 是沿射线的距离（世界单位）；<see cref="LocalPoint"/> 在命中对象的本地空间；
/// 带 UV 的拾取器（如 <c>ScopeScreen</c>）会填 <see cref="UV"/>。
/// </para>
/// </summary>
public struct ScopeHit
{
    /// <summary>命中的对象。</summary>
    public ScopeObject Target;

    /// <summary>沿射线的距离（世界单位）。</summary>
    public double Distance;

    /// <summary>世界空间命中点。</summary>
    public Vector3d WorldPoint;

    /// <summary>命中对象的本地空间命中点。</summary>
    public Vector3d LocalPoint;

    /// <summary>UV（只有带 UV 的拾取器才有值，例如 UI 屏）。</summary>
    public Vector2 UV;
}
