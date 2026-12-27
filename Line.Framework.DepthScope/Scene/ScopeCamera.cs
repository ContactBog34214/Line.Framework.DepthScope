using System.Numerics;
using Line.Framework.Types;

namespace Line.Framework.DepthScope.Scene;

/// <summary>
/// 相机：位置 + 三向旋转 + 透视参数。默认朝 +Z（朝屏幕里）看。
/// <para>
/// 投影到达 NDC 的 y 轴按框架统一约定为「向上」，这里把世界坐标的 +Y（向下）取反。
/// 深度映射到 [0,1]（近 0 远 1），与 <c>ClearDepthTarget(1)</c> + LessOrEqual 配套。
/// </para>
/// </summary>
public sealed class ScopeCamera
{
    private long version;
    private DynamicValue<Vector3d> position = new(Vector3d.Zero);
    private DynamicValue<Vector3d> rotation = new(Vector3d.Zero);
    private DynamicValue<float> fieldOfView = new(60f);
    private DynamicValue<float> near = new(1f);
    private DynamicValue<float> far = new(10000f);

    /// <summary>本相机的版本号：参数每变一次 +1。</summary>
    public long Version
    {
        get
        {
            lock (FrameworkSync.Gate)
                return version;
        }
    }

    /// <summary>世界空间位置。</summary>
    public DynamicValue<Vector3d> Position
    {
        get
        {
            lock (FrameworkSync.Gate)
                return position;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(position, value))
                    return;
                if (position != null)
                    position.OnChange -= HandleChanged;
                position = value ?? new(Vector3d.Zero);
                position.OnChange += HandleChanged;
                version++;
            }
        }
    }

    /// <summary>
    /// 三向旋转（度）：依次绕 X（俯仰）、Y（水平转向）、Z（滚转）旋转。
    /// <para>所以 <c>(俯仰, 水平角, 0)</c> 就是第一人称相机：转向不会带出倾侧。</para>
    /// </summary>
    public DynamicValue<Vector3d> Rotation
    {
        get
        {
            lock (FrameworkSync.Gate)
                return rotation;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(rotation, value))
                    return;
                if (rotation != null)
                    rotation.OnChange -= HandleChanged;
                rotation = value ?? new(Vector3d.Zero);
                rotation.OnChange += HandleChanged;
                version++;
            }
        }
    }

    /// <summary>纵向视场角（度，取值时会夹到 1..179）。</summary>
    public DynamicValue<float> FieldOfView
    {
        get
        {
            lock (FrameworkSync.Gate)
                return fieldOfView;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(fieldOfView, value))
                    return;
                if (fieldOfView != null)
                    fieldOfView.OnChange -= HandleChanged;
                fieldOfView = value ?? new(60f);
                fieldOfView.OnChange += HandleChanged;
                version++;
            }
        }
    }

    /// <summary>近裁剪面距离（与 Scope 坐标同单位，取值时至少 0.001）。</summary>
    public DynamicValue<float> Near
    {
        get
        {
            lock (FrameworkSync.Gate)
                return near;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(near, value))
                    return;
                if (near != null)
                    near.OnChange -= HandleChanged;
                near = value ?? new(1f);
                near.OnChange += HandleChanged;
                version++;
            }
        }
    }

    /// <summary>远裁剪面距离（取值时保证大于 <see cref="Near"/>）。</summary>
    public DynamicValue<float> Far
    {
        get
        {
            lock (FrameworkSync.Gate)
                return far;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(far, value))
                    return;
                if (far != null)
                    far.OnChange -= HandleChanged;
                far = value ?? new(10000f);
                far.OnChange += HandleChanged;
                version++;
            }
        }
    }

    private void HandleChanged<T>(T _)
    {
        lock (FrameworkSync.Gate)
            version++;
    }

    /// <summary>
    /// 相机朝向（世界空间单位向量）。默认（旋转为零）时是 +Z（朝屏幕里）。
    /// </summary>
    public Vector3d Forward
    {
        get
        {
            lock (FrameworkSync.Gate)
            {
                // 与 GetWorldMatrix 共用同一个旋转矩阵，避免两处公式各写各的
                Vector3d f = Vector3d.TransformNormal(
                    Vector3d.UnitZ,
                    ScopeObject.RotationFromEuler(rotation.Value)
                );
                return f.Normalized();
            }
        }
    }

    /// <summary>相机世界矩阵（仅平移与旋转，无缩放；双精度）。</summary>
    public Matrix4x4d GetWorldMatrix()
    {
        lock (FrameworkSync.Gate)
            return ScopeObject.RotationFromEuler(rotation.Value)
                * Matrix4x4d.CreateTranslation(position.Value);
    }

    /// <summary>只有旋转的相机矩阵（双精度，不含平移）。</summary>
    private Matrix4x4d GetRotationOnlyWorld()
    {
        lock (FrameworkSync.Gate)
            return ScopeObject.RotationFromEuler(rotation.Value);
    }

    /// <summary>
    /// 投影矩阵（双精度；深度 0..1，NDC y 向上，只含投影不含相机旋转/平移）。
    /// <para>SSAO / SSR 这类后处理要用 M33 / M43 从线性 z 反推 NDC z。</para>
    /// </summary>
    public Matrix4x4d GetProjectionD(Vector2 viewportSize, double? farOverride = null)
    {
        lock (FrameworkSync.Gate)
        {
        float aspect = viewportSize.Y > 0.001f ? viewportSize.X / viewportSize.Y : 1f;
        float fov = Math.Clamp(fieldOfView.Value, 1f, 179f);
        double n = MathF.Max(near.Value, 0.001f);
        double f = MathF.Max((float)(farOverride ?? far.Value), (float)(n + 0.001d));
        double t = Math.Tan(fov * (Math.PI / 180d) * 0.5d);

        // 行向量：clip = v * P
        //   x: x / (aspect * tanHalf)
        //   y: -y / tanHalf（世界 +Y 向下 → NDC +Y 向上）
        //   z: z * f/(f-n) - n*f/(f-n)，w = z（相机沿 +Z 看）
        return new Matrix4x4d
        {
            M11 = 1d / (aspect * t),
            M22 = -1d / t,
            M33 = f / (f - n),
            M34 = 1d,
            M43 = -n * f / (f - n),
            M44 = 0d,
        };
        }
    }

    /// <summary>
    /// 绝对世界坐标的 视图 × 投影 矩阵（双精度，<c>v * ViewProjection</c>）。
    /// 视口尺寸决定投影宽高比。
    /// </summary>
    public Matrix4x4d GetViewProjectionD(Vector2 viewportSize, double? farOverride = null)
    {
        lock (FrameworkSync.Gate)
        {
            Matrix4x4d world = GetWorldMatrix();
            if (!Matrix4x4d.Invert(world, out var view))
                view = Matrix4x4d.Identity;
            return view * GetProjectionD(viewportSize, farOverride);
        }
    }

    /// <summary>视图 × 投影矩阵（float，行向量约定）。视口尺寸决定投影宽高比。</summary>
    public Matrix4x4 GetViewProjection(Vector2 viewportSize)
    {
        lock (FrameworkSync.Gate)
            return GetViewProjectionD(viewportSize).ToFloat();
    }

    /// <summary>
    /// 相机相对渲染用的 视图 × 投影 矩阵（float）：矩阵<b>不含相机平移</b> ——
    /// 渲染器已先把顶点减去了相机位置（double 减法）再转 float，
    /// 这样世界坐标再大（几百万单位）顶点精度也不会抖。
    /// </summary>
    public Matrix4x4 GetCameraRelativeViewProjection(
        Vector2 viewportSize,
        double? farOverride = null
    )
    {
        lock (FrameworkSync.Gate)
        {
            Matrix4x4d rot = GetRotationOnlyWorld();
            if (!Matrix4x4d.Invert(rot, out var viewRot))
                viewRot = Matrix4x4d.Identity;
            return (viewRot * GetProjectionD(viewportSize, farOverride)).ToFloat();
        }
    }

    /// <summary>
    /// 世界坐标 → 视口像素坐标（左上原点、y 向下）。
    /// <para>
    /// 视口尺寸决定投影的宽高比，要和渲染该视口时传的像素尺寸一致。
    /// 点在相机背后（裁剪 w ≤ 0）时返回 false。
    /// </para>
    /// </summary>
    public bool TryProject(
        Vector2 viewportSize,
        Vector3d worldPosition,
        out Vector2 viewportPoint
    )
    {
        lock (FrameworkSync.Gate)
            return TryProjectCore(viewportSize, worldPosition, out viewportPoint);
    }

    private bool TryProjectCore(
        Vector2 viewportSize,
        Vector3d worldPosition,
        out Vector2 viewportPoint
    )
    {
        Matrix4x4d vp = GetViewProjectionD(viewportSize);

        // 行向量变换：clip = (x,y,z,1) * vp
        double cx = worldPosition.X * vp.M11 + worldPosition.Y * vp.M21 + worldPosition.Z * vp.M31 + vp.M41;
        double cy = worldPosition.X * vp.M12 + worldPosition.Y * vp.M22 + worldPosition.Z * vp.M32 + vp.M42;
        double cw = worldPosition.X * vp.M14 + worldPosition.Y * vp.M24 + worldPosition.Z * vp.M34 + vp.M44;

        if (cw <= 1e-9)
        {
            viewportPoint = default;
            return false;
        }

        double ndcX = cx / cw;
        double ndcY = cy / cw;

        viewportPoint = new Vector2(
            (float)((ndcX * 0.5d + 0.5d) * viewportSize.X),
            (float)((0.5d - ndcY * 0.5d) * viewportSize.Y)
        );
        return true;
    }

    /// <summary>
    /// 视口像素坐标 → 世界空间射线（<see cref="TryProject"/> 的逆）。
    /// <para>射线起点在近裁剪面上，方向已归一化；投影矩阵不可逆时返回 false。</para>
    /// </summary>
    /// <param name="viewportPoint">视口内像素坐标（左上原点、y 向下）</param>
    /// <param name="viewportSize">视口像素尺寸（决定投影宽高比，要和渲染时一致）</param>
    /// <param name="ray">世界射线</param>
    public bool TryUnproject(Vector2 viewportPoint, Vector2 viewportSize, out ScopeRay ray)
    {
        lock (FrameworkSync.Gate)
            return TryUnprojectCore(viewportPoint, viewportSize, out ray);
    }

    private bool TryUnprojectCore(Vector2 viewportPoint, Vector2 viewportSize, out ScopeRay ray)
    {
        ray = default;
        if (viewportSize.X <= 0f || viewportSize.Y <= 0f)
            return false;

        Matrix4x4d vp = GetViewProjectionD(viewportSize);
        if (!Matrix4x4d.Invert(vp, out var inverse))
            return false;

        double ndcX = (double)viewportPoint.X / viewportSize.X * 2d - 1d;
        double ndcY = 1d - (double)viewportPoint.Y / viewportSize.Y * 2d;

        // 反投影近 / 远平面上的两个点（w 除法）
        static bool Unproject(in Matrix4x4d inv, double x, double y, double z, out Vector3d p)
        {
            double px = x * inv.M11 + y * inv.M21 + z * inv.M31 + inv.M41;
            double py = x * inv.M12 + y * inv.M22 + z * inv.M32 + inv.M42;
            double pz = x * inv.M13 + y * inv.M23 + z * inv.M33 + inv.M43;
            double pw = x * inv.M14 + y * inv.M24 + z * inv.M34 + inv.M44;
            if (Math.Abs(pw) < 1e-12)
            {
                p = default;
                return false;
            }
            p = new Vector3d(px / pw, py / pw, pz / pw);
            return true;
        }

        if (!Unproject(inverse, ndcX, ndcY, 0d, out var p0) || !Unproject(inverse, ndcX, ndcY, 1d, out var p1))
            return false;

        Vector3d dir = p1 - p0;
        double len = dir.Length();
        if (len < 1e-12)
            return false;

        ray = new ScopeRay(p0, dir / len);
        return true;
    }
}
