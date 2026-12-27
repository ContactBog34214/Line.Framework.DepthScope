namespace Line.Framework.DepthScope.Scene;

/// <summary>裁剪平面：内部 = <c>Dot(Normal, p) &lt;= Offset</c>。</summary>
public readonly record struct ScopeClipPlane(Vector3d Normal, double Offset)
{
    /// <summary>点到平面的有符号距离：&lt;= 0 在内部。</summary>
    public double SignedDistance(Vector3d p) => Vector3d.Dot(Normal, p) - Offset;
}

/// <summary>
/// 3D 凸体裁剪区（平面交集），对应 UI 的 <c>UIClipRegion</c>。
/// <para>
/// 与 UI 的多边形裁剪区不同，3D 里用一组平面表达凸多面体：单个裁剪盒 = 6 个平面，
/// 多层嵌套裁剪 = 平面并集（取交集）。<c>default</c> 表示“没有裁剪”，
/// <see cref="Empty"/> 表示“被完全裁掉”—— 两者必须区分开（零尺寸的裁剪区不能退化成不裁剪）。
/// </para>
/// </summary>
public readonly struct ScopeClipVolume
{
    /// <summary>null = 没有裁剪；空数组 = 空集（什么都画不出来）。</summary>
    private readonly ScopeClipPlane[] planes;

    private ScopeClipVolume(ScopeClipPlane[] planes) => this.planes = planes;

    /// <summary>是否存在裁剪（包括“完全裁掉”）。</summary>
    public bool HasClip => planes != null;

    /// <summary>空集：存在裁剪，但没有任何点能满足（子树的顶点全部应被剔除）。</summary>
    public static ScopeClipVolume Empty { get; } = new([]);

    /// <summary>有裁剪但交集为空。</summary>
    public bool IsEmpty => planes != null && planes.Length == 0;

    /// <summary>裁剪平面（无裁剪时为空 span）。</summary>
    public ReadOnlySpan<ScopeClipPlane> Planes => planes;

    /// <summary>
    /// 轴对齐盒（本地/世界空间的盒体）→ 6 个裁剪平面。
    /// 任一轴半长 &lt;= 0 时返回 <see cref="Empty"/>（盒子退化没了）。
    /// </summary>
    public static ScopeClipVolume FromBox(Vector3d center, Vector3d halfExtents)
    {
        if (halfExtents.X <= 0d || halfExtents.Y <= 0d || halfExtents.Z <= 0d)
            return Empty;

        return new ScopeClipVolume([
            new ScopeClipPlane(Vector3d.UnitX, center.X + halfExtents.X),
            new ScopeClipPlane(-Vector3d.UnitX, -(center.X - halfExtents.X)),
            new ScopeClipPlane(Vector3d.UnitY, center.Y + halfExtents.Y),
            new ScopeClipPlane(-Vector3d.UnitY, -(center.Y - halfExtents.Y)),
            new ScopeClipPlane(Vector3d.UnitZ, center.Z + halfExtents.Z),
            new ScopeClipPlane(-Vector3d.UnitZ, -(center.Z - halfExtents.Z)),
        ]);
    }

    /// <summary>单个裁剪平面构成的裁剪区（内部 = <c>Dot(Normal, p) &lt;= Offset</c>）。</summary>
    public static ScopeClipVolume FromPlane(ScopeClipPlane plane) => new([plane]);

    /// <summary>由中心 + 尺寸构造轴对齐盒。</summary>
    public static ScopeClipVolume FromBox(Vector3d center, double sizeX, double sizeY, double sizeZ) =>
        FromBox(center, new Vector3d(sizeX * 0.5d, sizeY * 0.5d, sizeZ * 0.5d));

    /// <summary>
    /// 两个裁剪区取交集（平面拼接）。任一方为 <c>default</c>（不裁剪）→ 返回另一方。
    /// </summary>
    public ScopeClipVolume Intersect(in ScopeClipVolume other)
    {
        if (!other.HasClip)
            return this;
        if (!HasClip)
            return other;
        if (IsEmpty || other.IsEmpty)
            return Empty;

        var merged = new ScopeClipPlane[planes.Length + other.planes.Length];
        planes.CopyTo(merged, 0);
        other.planes.CopyTo(merged, planes.Length);
        return new ScopeClipVolume(merged);
    }

    /// <summary>
    /// 把裁剪区从本地空间变换到 <paramref name="m"/> 所在的（世界/相机相对）空间。
    /// <para>
    /// 平面 (n, d) 变换：<c>n' = n · (M⁻¹)ᵀ</c>，<c>d' = d − n · t⁻¹</c>
    /// （<c>t⁻¹</c> 是逆矩阵的平移分量）；矩阵不可逆时返回 <see cref="Empty"/>。
    /// </para>
    /// </summary>
    public ScopeClipVolume Transformed(in Matrix4x4d m)
    {
        if (!HasClip)
            return this;
        if (IsEmpty)
            return Empty;
        if (!Matrix4x4d.Invert(m, out var inv))
            return Empty;

        Matrix4x4d invTranspose = Matrix4x4d.Transpose(inv);
        var t = new Vector3d(inv.M41, inv.M42, inv.M43);
        var result = new ScopeClipPlane[planes.Length];
        for (int i = 0; i < planes.Length; i++)
        {
            Vector3d n = planes[i].Normal;
            Vector3d n2 = Vector3d.TransformNormal(n, invTranspose);
            double d2 = planes[i].Offset - Vector3d.Dot(n, t);
            result[i] = new ScopeClipPlane(n2, d2);
        }
        return new ScopeClipVolume(result);
    }

    /// <summary>点是否在裁剪区内部（无裁剪时永远 true）。</summary>
    public bool Contains(Vector3d point)
    {
        if (!HasClip)
            return true;
        if (IsEmpty)
            return false;

        const double Eps = 1e-9;
        for (int i = 0; i < planes.Length; i++)
            if (planes[i].SignedDistance(point) > Eps)
                return false;
        return true;
    }
}
