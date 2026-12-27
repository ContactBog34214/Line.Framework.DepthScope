using System.Globalization;
using System.Numerics;
using Line.Framework.Types;
using Line.Framework.DepthScope.Scene;
using Line.Framework.DepthScope.Materials;
using Line.Framework.DepthScope.Graphics;

namespace Line.Framework.DepthScope.Objects;

/// <summary>
/// OBJ 模型对象：加载时一次性解析成若干个 <see cref="ScopeMeshPart"/> 子对象
/// （按 <c>g</c> 分组切 submesh），每个子网格可以单独指定材质。
/// <para>
/// <b>坐标系换算</b>：OBJ 惯例是 Y 向上、右手系；本框架世界是 +Y 向下、+Z 朝屏幕里，
/// 两者相差绕 X 轴 180°（<c>(x, y, z) → (x, -y, -z)</c>），默认自动换算。
/// </para>
/// <para>
/// 没有法线的面用平面法线兜底；多边形按扇形三角化；索引在解析时展开成三角形列表
/// （渲染端与 UI 一样不用索引缓冲）。
/// </para>
/// </summary>
public sealed class ScopeOBJ : ScopeContainer
{
    private readonly List<ScopeMeshPart> parts = [];
    private readonly Dictionary<string, ScopeMeshPart> nameIndex = [];

    /// <summary>子网格（<c>ScopeMeshPart</c>），顺序 = OBJ 中首次出现的顺序。</summary>
    public IReadOnlyList<ScopeMeshPart> Parts
    {
        get
        {
            lock (FrameworkSync.Gate)
                return parts.ToArray();
        }
    }

    private ScopeOBJ() { }

    /// <summary>从文件加载 OBJ。</summary>
    /// <param name="path">OBJ 文件路径</param>
    /// <param name="yUp">是否把 OBJ 的 Y 向上坐标换算到本框架的 Y 向下（默认 true）</param>
    public static ScopeOBJ Load(string path, bool yUp = true) =>
        Parse(File.ReadAllText(path), yUp);

    /// <summary>从文本解析 OBJ。</summary>
    public static ScopeOBJ Parse(string text, bool yUp = true)
    {
        ArgumentNullException.ThrowIfNull(text);

        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();

        var groups = new List<Group>();
        var groupByName = new Dictionary<string, Group>(StringComparer.Ordinal);
        Group current = GetGroup("default");

        var white = new RgbaFloat(1f, 1f, 1f, 1f);

        Group GetGroup(string name)
        {
            if (string.IsNullOrEmpty(name))
                name = "default";
            if (!groupByName.TryGetValue(name, out var g))
            {
                g = new Group { Name = name };
                groupByName[name] = g;
                groups.Add(g);
            }
            return g;
        }

        using var reader = new StringReader(text);
        string line;
        while ((line = reader.ReadLine()) != null)
        {
            int hash = line.IndexOf('#');
            if (hash >= 0)
                line = line[..hash];
            line = line.Trim();
            if (line.Length == 0)
                continue;

            var tokens = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
                continue;

            switch (tokens[0])
            {
                case "v" when tokens.Length >= 4:
                    positions.Add(ParseVec3(tokens, 1, yUp));
                    break;

                case "vn" when tokens.Length >= 4:
                    normals.Add(ParseVec3(tokens, 1, yUp));
                    break;

                case "vt" when tokens.Length >= 2:
                    uvs.Add(
                        new Vector2(
                            ParseFloat(tokens[1]),
                            tokens.Length >= 3 ? ParseFloat(tokens[2]) : 0f
                        )
                    );
                    break;

                case "g":
                    current = GetGroup(tokens.Length >= 2 ? tokens[1] : "default");
                    break;

                case "usemtl":
                    if (tokens.Length >= 2)
                        current.MaterialName = tokens[1];
                    break;

                case "f" when tokens.Length >= 4:
                    ParseFace(tokens, current, positions, normals, uvs, white);
                    break;
            }
        }

        var obj = new ScopeOBJ();
        foreach (var g in groups)
        {
            if (g.Vertices.Count < 3)
                continue;

            var part = new ScopeMeshPart(g.Vertices)
            {
                Name = g.Name,
                // 子网格的局部变换就是 OBJ 本地空间，父级（本对象）负责放置
            };
            obj.AddChild(part);
            obj.parts.Add(part);
            obj.nameIndex[g.Name] = part;
            if (!string.IsNullOrEmpty(g.MaterialName))
                obj.nameIndex.TryAdd(g.MaterialName, part);
        }

        return obj;
    }

    /// <summary>
    /// 按 submesh 名称（<c>g</c> 分组名或 <c>usemtl</c> 名称）指定材质。
    /// </summary>
    /// <returns>找到了对应子网格并设置成功时为 true。</returns>
    public bool SetMaterial(string name, ScopeMaterial material)
    {
        lock (FrameworkSync.Gate)
            return SetMaterialByNameCore(name, material);
    }

    private bool SetMaterialByNameCore(string name, ScopeMaterial material)
    {
        if (string.IsNullOrEmpty(name) || !nameIndex.TryGetValue(name, out var part))
            return false;
        part.Material = material;
        return true;
    }

    /// <summary>按子网格下标指定材质。</summary>
    public bool SetMaterial(int index, ScopeMaterial material)
    {
        lock (FrameworkSync.Gate)
            return SetMaterialByIndexCore(index, material);
    }

    private bool SetMaterialByIndexCore(int index, ScopeMaterial material)
    {
        if (index < 0 || index >= parts.Count)
            return false;
        parts[index].Material = material;
        return true;
    }

    /// <summary>取指定名称对应子网格的材质（没有显式材质时为 null）。</summary>
    public ScopeMaterial GetMaterial(string name) =>
        !string.IsNullOrEmpty(name) && nameIndex.TryGetValue(name, out var part)
            ? part.Material
            : null;

    private sealed class Group
    {
        public string Name;
        public string MaterialName;
        public readonly List<ScopeVertex> Vertices = [];
    }

    private static float ParseFloat(string s) =>
        float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0f;

    private static Vector3 ParseVec3(string[] tokens, int start, bool yUp)
    {
        float x = ParseFloat(tokens[start]);
        float y = ParseFloat(tokens[start + 1]);
        float z = ParseFloat(tokens[start + 2]);
        return yUp ? new Vector3(x, -y, -z) : new Vector3(x, y, z);
    }

    private static void ParseFace(
        string[] tokens,
        Group group,
        List<Vector3> positions,
        List<Vector3> normals,
        List<Vector2> uvs,
        RgbaFloat white
    )
    {
        var corners = new List<ScopeVertex>(tokens.Length - 1);

        for (int i = 1; i < tokens.Length; i++)
        {
            var spec = tokens[i].Split('/');
            int vi = ResolveIndex(spec.Length > 0 ? spec[0] : "", positions.Count);
            if (vi < 0)
                return;

            int ti = spec.Length > 1 && spec[1].Length > 0 ? ResolveIndex(spec[1], uvs.Count) : -1;
            int ni = spec.Length > 2 && spec[2].Length > 0 ? ResolveIndex(spec[2], normals.Count) : -1;

            var v = new ScopeVertex
            {
                Position = positions[vi],
                Normal = ni >= 0 ? SafeNormalize(normals[ni]) : Vector3.Zero,
                Color = white,
                UV = ti >= 0 ? uvs[ti] : Vector2.Zero,
            };
            corners.Add(v);
        }

        if (corners.Count < 3)
            return;

        // 扇形三角化
        for (int i = 1; i + 1 < corners.Count; i++)
        {
            var a = corners[0];
            var b = corners[i];
            var c = corners[i + 1];

            var faceNormal = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
            float len = faceNormal.Length();
            bool valid = len > 1e-8f;
            if (valid)
                faceNormal /= len;
            else
                faceNormal = new Vector3(0f, -1f, 0f);

            if (a.Normal == Vector3.Zero)
                a.Normal = faceNormal;
            if (b.Normal == Vector3.Zero)
                b.Normal = faceNormal;
            if (c.Normal == Vector3.Zero)
                c.Normal = faceNormal;

            group.Vertices.Add(a);
            group.Vertices.Add(b);
            group.Vertices.Add(c);
        }
    }

    private static int ResolveIndex(string token, int count)
    {
        if (string.IsNullOrEmpty(token) || !int.TryParse(token, out int idx))
            return -1;
        if (idx > 0)
            return idx - 1 < count ? idx - 1 : -1;
        if (idx < 0)
        {
            int resolved = count + idx;
            return resolved >= 0 && resolved < count ? resolved : -1;
        }
        return -1;
    }

    private static Vector3 SafeNormalize(Vector3 v)
    {
        float len = v.Length();
        return len > 1e-8f ? v / len : new Vector3(0f, -1f, 0f);
    }
}
