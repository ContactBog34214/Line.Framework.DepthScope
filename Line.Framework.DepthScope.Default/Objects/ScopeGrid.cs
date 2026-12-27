using System.Numerics;
using Line.Framework.Types;
using Line.Framework.DepthScope.Scene;
using Line.Framework.DepthScope.Materials;
using Line.Framework.DepthScope.Graphics;

namespace Line.Framework.DepthScope.Objects;

/// <summary>
/// 坐标网格：在对象本地空间的 <b>XZ 平面</b>（y = 0）上画一组等距线，
/// 位于原点的两条线可以单独着色当作 X / Z 轴。
/// <para>
/// 每条线是平放在平面上的细长四边形（法线朝上 / -Y），所以要当“地面”用时
/// 把对象的 <see cref="ScopeObject.Position"/> 放到物体下方即可。
/// </para>
/// </summary>
public sealed class ScopeGrid : ScopeObject
{
    private float cellSize = 100f;
    private int halfCells = 10;
    private float lineWidth = 1.5f;
    private RgbaFloat color = new(0.32f, 0.34f, 0.42f, 1f);
    private RgbaFloat axisXColor = new(1f, 0.35f, 0.35f, 1f);
    private RgbaFloat axisZColor = new(0.4f, 0.6f, 1f, 1f);
    private bool showAxes = true;

    /// <summary>网格间距（Scope 单位）。</summary>
    public float CellSize
    {
        get
        {
            lock (FrameworkSync.Gate)
                return cellSize;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
            float v = MathF.Max(value, 0.001f);
            if (cellSize == v)
                return;
            cellSize = v;
            InvalidateContent();
            }
        }
    }

    /// <summary>原点两侧各有多少格（总范围 = ±<c>HalfCells × CellSize</c>）。</summary>
    public int HalfCells
    {
        get
        {
            lock (FrameworkSync.Gate)
                return halfCells;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
            int v = Math.Clamp(value, 1, 512);
            if (halfCells == v)
                return;
            halfCells = v;
            InvalidateContent();
            }
        }
    }

    /// <summary>线宽（Scope 单位，平面内的粗细）。</summary>
    public float LineWidth
    {
        get
        {
            lock (FrameworkSync.Gate)
                return lineWidth;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
            float v = MathF.Max(value, 0.001f);
            if (lineWidth == v)
                return;
            lineWidth = v;
            InvalidateContent();
            }
        }
    }

    /// <summary>普通网格线的颜色。</summary>
    public RgbaFloat Color
    {
        get
        {
            lock (FrameworkSync.Gate)
                return color;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
            if (color.Equals(value))
                return;
            color = value;
            InvalidateContent();
            }
        }
    }

    /// <summary>X 轴（z = 0 那条）的颜色。</summary>
    public RgbaFloat AxisXColor
    {
        get
        {
            lock (FrameworkSync.Gate)
                return axisXColor;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
            if (axisXColor.Equals(value))
                return;
            axisXColor = value;
            InvalidateContent();
            }
        }
    }

    /// <summary>Z 轴（x = 0 那条）的颜色。</summary>
    public RgbaFloat AxisZColor
    {
        get
        {
            lock (FrameworkSync.Gate)
                return axisZColor;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
            if (axisZColor.Equals(value))
                return;
            axisZColor = value;
            InvalidateContent();
            }
        }
    }

    /// <summary>是否把两条过原点的线画成轴色（关掉就全部用 <see cref="Color"/>）。</summary>
    public bool ShowAxes
    {
        get
        {
            lock (FrameworkSync.Gate)
                return showAxes;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
            if (showAxes == value)
                return;
            showAxes = value;
            InvalidateContent();
            }
        }
    }

    /// <inheritdoc/>
    protected override void BuildContent(IScopeVertexWriter writer, ScopeBuildContext context)
    {
        float extent = halfCells * cellSize;
        float hw = lineWidth * 0.5f;
        var normal = new Vector3(0f, -1f, 0f); // 朝上（世界 +Y 向下）

        // 平行于 X 轴的线（位于某个 z）
        void LineAlongX(float z, RgbaFloat c)
        {
            writer.Quad(
                new ScopeVertex(new Vector3(-extent, 0f, z - hw), normal, c),
                new ScopeVertex(new Vector3(extent, 0f, z - hw), normal, c),
                new ScopeVertex(new Vector3(-extent, 0f, z + hw), normal, c),
                new ScopeVertex(new Vector3(extent, 0f, z + hw), normal, c)
            );
        }

        // 平行于 Z 轴的线（位于某个 x）
        void LineAlongZ(float x, RgbaFloat c)
        {
            writer.Quad(
                new ScopeVertex(new Vector3(x - hw, 0f, -extent), normal, c),
                new ScopeVertex(new Vector3(x + hw, 0f, -extent), normal, c),
                new ScopeVertex(new Vector3(x - hw, 0f, extent), normal, c),
                new ScopeVertex(new Vector3(x + hw, 0f, extent), normal, c)
            );
        }

        for (int i = -halfCells; i <= halfCells; i++)
        {
            float offset = i * cellSize;
            bool isAxis = i == 0;

            if (isAxis && !showAxes)
            {
                LineAlongX(offset, color); // z = 0 即 X 轴
                LineAlongZ(offset, color); // x = 0 即 Z 轴
                continue;
            }

            LineAlongX(offset, isAxis ? axisXColor : color);
            LineAlongZ(offset, isAxis ? axisZColor : color);
        }
    }
}
