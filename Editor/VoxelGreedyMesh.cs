using System;
using System.Collections.Generic;
using System.Text;

public static class VoxelGreedyMesh
{
    public const int ChunkSize = 4;
    public const int PackBias = 1 << 20;

    public struct Quad
    {
        public int face;
        public int plane;
        public int u;
        public int v;
        public int width;
        public int height;
    }

    public struct FaceLayout
    {
        public readonly int normalAxis;
        public readonly int normalSign;
        public readonly int uAxis;
        public readonly int vAxis;

        public FaceLayout(int normalAxis, int normalSign, int uAxis, int vAxis)
        {
            this.normalAxis = normalAxis;
            this.normalSign = normalSign;
            this.uAxis = uAxis;
            this.vAxis = vAxis;
        }
    }

    // Outward winding: u cross v points out of the occupied voxel.
    public static readonly FaceLayout[] Layouts =
    {
        new FaceLayout(0, 1, 1, 2),
        new FaceLayout(0, -1, 2, 1),
        new FaceLayout(1, 1, 2, 0),
        new FaceLayout(1, -1, 0, 2),
        new FaceLayout(2, 1, 0, 1),
        new FaceLayout(2, -1, 1, 0)
    };

    public static int WordsForChunk(int chunkSize)
    {
        int volume = chunkSize * chunkSize * chunkSize;
        return (volume + 31) >> 5;
    }

    public static bool InPackRange(int value)
    {
        return value >= -PackBias && value < PackBias;
    }

    public static int FloorDiv(int value, int divisor)
    {
        int quotient = value / divisor;
        int remainder = value % divisor;
        if (remainder != 0 && value < 0)
            quotient--;
        return quotient;
    }

    public static long PackChunk(int x, int y, int z)
    {
        return ((long)(x + PackBias) << 42) | ((long)(y + PackBias) << 21) | (uint)(z + PackBias);
    }

    public static long PackUV(int u, int v)
    {
        return ((long)(uint)u << 32) | (uint)v;
    }

    public static int UnpackU(long key)
    {
        return (int)(key >> 32);
    }

    public static int UnpackV(long key)
    {
        return (int)key;
    }

    public static void WriteOccupied(uint[] bits, int chunkWordOffset, int local)
    {
        int word = chunkWordOffset + (local >> 5);
        bits[word] |= 1u << (local & 31);
    }

    public static bool ReadOccupied(uint[] bits, int chunkWordOffset, int local)
    {
        int word = chunkWordOffset + (local >> 5);
        if (bits == null || (uint)word >= (uint)bits.Length)
            return false;
        return (bits[word] & (1u << (local & 31))) != 0;
    }

    public static void FaceCoordinates(int face, int x, int y, int z, out int plane, out int u, out int v)
    {
        FaceLayout layout = Layouts[face];
        int normal = layout.normalAxis == 0 ? x : layout.normalAxis == 1 ? y : z;
        plane = normal + (layout.normalSign > 0 ? 1 : 0);
        u = layout.uAxis == 0 ? x : layout.uAxis == 1 ? y : z;
        v = layout.vAxis == 0 ? x : layout.vAxis == 1 ? y : z;
    }

    public static void Corner(Quad quad, int corner, out int x, out int y, out int z)
    {
        FaceLayout layout = Layouts[quad.face];
        int normal = quad.plane;
        int u = quad.u;
        int v = quad.v;
        if (corner == 1 || corner == 2)
            u += quad.width;
        if (corner == 2 || corner == 3)
            v += quad.height;
        x = layout.normalAxis == 0 ? normal : layout.uAxis == 0 ? u : v;
        y = layout.normalAxis == 1 ? normal : layout.uAxis == 1 ? u : v;
        z = layout.normalAxis == 2 ? normal : layout.uAxis == 2 ? u : v;
    }

    public static void MultiplyAffine(
        float m00, float m01, float m02, float m03,
        float m10, float m11, float m12, float m13,
        float m20, float m21, float m22, float m23,
        float x, float y, float z,
        out float ox, out float oy, out float oz)
    {
        ox = m00 * x + m01 * y + m02 * z + m03;
        oy = m10 * x + m11 * y + m12 * z + m13;
        oz = m20 * x + m21 * y + m22 * z + m23;
    }

    public static bool IsOwnedMeshPath(string path, string ownerKey, string[] recordedPaths)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(ownerKey) || recordedPaths == null)
            return false;
        string normalized = path.Replace('\\', '/');
        if (!normalized.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
            return false;
        if (normalized.IndexOf("/" + ownerKey + "/", StringComparison.OrdinalIgnoreCase) < 0)
            return false;
        for (int i = 0; i < recordedPaths.Length; i++)
        {
            if (string.IsNullOrEmpty(recordedPaths[i]))
                continue;
            if (string.Equals(recordedPaths[i].Replace('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static int CollectChunk(
        int chunkX,
        int chunkY,
        int chunkZ,
        uint[] bits,
        int bitWordOffset,
        int chunkSize,
        Func<int, int, int, bool> occupied,
        VoxelFaceField field,
        int maxExposed)
    {
        if (field == null || occupied == null || bits == null || chunkSize <= 0)
            return -1;
        if (!InPackRange(chunkX) || !InPackRange(chunkY) || !InPackRange(chunkZ))
            return -1;

        int originX = chunkX * chunkSize;
        int originY = chunkY * chunkSize;
        int originZ = chunkZ * chunkSize;
        int volume = chunkSize * chunkSize * chunkSize;
        for (int local = 0; local < volume; local++)
        {
            if (!ReadOccupied(bits, bitWordOffset, local))
                continue;

            int lx = local % chunkSize;
            int ly = (local / chunkSize) % chunkSize;
            int lz = local / (chunkSize * chunkSize);
            int x = originX + lx;
            int y = originY + ly;
            int z = originZ + lz;
            for (int face = 0; face < 6; face++)
            {
                int nx = x + (face == 0 ? 1 : face == 1 ? -1 : 0);
                int ny = y + (face == 2 ? 1 : face == 3 ? -1 : 0);
                int nz = z + (face == 4 ? 1 : face == 5 ? -1 : 0);
                if (occupied(nx, ny, nz))
                    continue;
                if (!field.TryAdd(face, x, y, z, maxExposed))
                    return -2;
            }
        }

        return 0;
    }

    public static bool RunChecks(out string report)
    {
        Check check = new Check();
        CheckTransform(check);
        CheckOwnership(check);
        CheckSingleVoxel(check);
        CheckFloor(check);
        CheckWall(check);
        CheckStairs(check);
        CheckChunkBoundary(check);
        CheckSolidInterior(check);
        report = check.Text.ToString();
        return check.Failures == 0;
    }

    static void CheckTransform(Check check)
    {
        float ox, oy, oz;
        MultiplyAffine(1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f, 3f, 4f, 5f, out ox, out oy, out oz);
        if (ox != 3f || oy != 4f || oz != 5f)
        {
            check.Fail("root-identity", ox + "," + oy + "," + oz);
            return;
        }

        // Yaw 90, scale 2, translation (10, 2, -4). world (12, 4, -8) -> local (2, 1, 1).
        MultiplyAffine(
            0f, 0f, -0.5f, -2f,
            0f, 0.5f, 0f, -1f,
            0.5f, 0f, 0f, -5f,
            12f, 4f, -8f,
            out ox, out oy, out oz);
        if (ox != 2f || oy != 1f || oz != 1f)
        {
            check.Fail("root-yaw-scale", ox + "," + oy + "," + oz);
            return;
        }

        check.Pass("root-transform");
    }

    static void CheckOwnership(Check check)
    {
        const string key = "abc123";
        string[] owned =
        {
            "Assets/Room_VoxelColliders/" + key + "/VoxelCollider_0.asset",
            "Assets/Room_VoxelColliders/" + key + "/VoxelCollider_1.asset"
        };
        if (!IsOwnedMeshPath(owned[0], key, owned))
        {
            check.Fail("asset-owned", "recorded path was rejected");
            return;
        }

        if (IsOwnedMeshPath("Assets/Room_VoxelColliders/other999/VoxelCollider_0.asset", key, owned))
        {
            check.Fail("asset-other", "another object path was accepted");
            return;
        }

        if (IsOwnedMeshPath("Assets/Room_VoxelColliders/" + key + "/VoxelCollider_2.asset", key, owned))
        {
            check.Fail("asset-unlisted", "unlisted path was accepted");
            return;
        }

        string[] outside = { "Assets/Other/VoxelCollider_0.asset" };
        if (IsOwnedMeshPath(outside[0], key, outside))
        {
            check.Fail("asset-outside", "path outside the owner folder was accepted");
            return;
        }

        check.Pass("asset-ownership");
    }

    static void CheckSingleVoxel(Check check)
    {
        if (!Build(check, "winding", FillOne, out List<Quad> quads, out HashSet<Cell> exposed))
            return;
        if (quads.Count != 6 || exposed.Count != 6)
        {
            check.Fail("winding", "faces " + quads.Count);
            return;
        }

        int[] expectedX = { 1, -1, 0, 0, 0, 0 };
        int[] expectedY = { 0, 0, 1, -1, 0, 0 };
        int[] expectedZ = { 0, 0, 0, 0, 1, -1 };
        for (int i = 0; i < quads.Count; i++)
        {
            Quad quad = quads[i];
            if (!Cross(quad, out int nx, out int ny, out int nz))
            {
                check.Fail("winding", "degenerate face " + quad.face);
                return;
            }

            int area = quad.width * quad.height;
            if (nx != expectedX[quad.face] * area || ny != expectedY[quad.face] * area || nz != expectedZ[quad.face] * area)
            {
                check.Fail("winding", "face " + quad.face + " normal " + nx + "," + ny + "," + nz);
                return;
            }
        }

        check.Pass("winding");
    }

    static void CheckFloor(Check check)
    {
        if (!Build(check, "floor", (grid) => grid.Fill(0, 5, 0, 0, 0, 2), out List<Quad> quads, out _))
            return;
        if (!ExpectFace(check, "floor", quads, 0, 1, 3))
            return;
        if (!ExpectFace(check, "floor", quads, 1, 1, 3))
            return;
        if (!ExpectFace(check, "floor", quads, 2, 1, 18))
            return;
        if (!ExpectFace(check, "floor", quads, 3, 1, 18))
            return;
        if (!ExpectFace(check, "floor", quads, 4, 1, 6))
            return;
        if (!ExpectFace(check, "floor", quads, 5, 1, 6))
            return;
        check.Pass("floor");
    }

    static void CheckWall(Check check)
    {
        if (!Build(check, "wall", (grid) => grid.Fill(0, 0, 0, 5, 0, 2), out List<Quad> quads, out _))
            return;
        if (!ExpectFace(check, "wall", quads, 0, 1, 18))
            return;
        if (!ExpectFace(check, "wall", quads, 1, 1, 18))
            return;
        if (!ExpectFace(check, "wall", quads, 2, 1, 3))
            return;
        if (!ExpectFace(check, "wall", quads, 3, 1, 3))
            return;
        check.Pass("wall");
    }

    static void CheckStairs(Check check)
    {
        if (!Build(check, "stairs", (grid) =>
            {
                grid.Set(3, 0, 0);
                grid.Set(4, 0, 0);
                grid.Set(4, 1, 0);
                grid.Set(5, 0, 0);
                grid.Set(5, 1, 0);
                grid.Set(5, 2, 0);
            }, out _, out _))
            return;
        check.Pass("stairs");
    }

    static void CheckChunkBoundary(Check check)
    {
        if (!Build(check, "chunk", (grid) => grid.Fill(-1, 3, 0, 0, 0, 0), out List<Quad> quads, out HashSet<Cell> exposed))
            return;
        if (!ExpectFace(check, "chunk", quads, 2, 1, 5))
            return;
        if (!ExpectFace(check, "chunk", quads, 0, 1, 1))
            return;
        if (!ExpectFace(check, "chunk", quads, 1, 1, 1))
            return;
        foreach (Cell cell in exposed)
        {
            bool internalPlane = cell.face == 0 && cell.plane > -1 && cell.plane < 4;
            internalPlane |= cell.face == 1 && cell.plane > -1 && cell.plane < 4;
            if (internalPlane)
            {
                check.Fail("chunk", "internal face " + cell.face + " plane " + cell.plane);
                return;
            }
        }

        check.Pass("chunk-boundary");
    }

    static void CheckSolidInterior(Check check)
    {
        if (!Build(check, "solid", (grid) => grid.Fill(0, 7, 0, 3, 0, 3), out List<Quad> quads, out _))
            return;
        if (quads.Count != 6)
        {
            check.Fail("solid", "quads " + quads.Count);
            return;
        }

        if (!ExpectFace(check, "solid", quads, 0, 1, 16))
            return;
        if (!ExpectFace(check, "solid", quads, 1, 1, 16))
            return;
        check.Pass("interior");
    }

    static bool ExpectFace(Check check, string name, List<Quad> quads, int face, int quadCount, int area)
    {
        int found = 0;
        int covered = 0;
        for (int i = 0; i < quads.Count; i++)
        {
            if (quads[i].face != face)
                continue;
            found++;
            covered += quads[i].width * quads[i].height;
        }

        if (found != quadCount || covered != area)
        {
            check.Fail(name, "face " + face + " quads " + found + " area " + covered);
            return false;
        }

        return true;
    }

    static bool Cross(Quad quad, out int nx, out int ny, out int nz)
    {
        Corner(quad, 0, out int x0, out int y0, out int z0);
        Corner(quad, 1, out int x1, out int y1, out int z1);
        Corner(quad, 2, out int x2, out int y2, out int z2);
        int ax = x1 - x0;
        int ay = y1 - y0;
        int az = z1 - z0;
        int bx = x2 - x0;
        int by = y2 - y0;
        int bz = z2 - z0;
        nx = ay * bz - az * by;
        ny = az * bx - ax * bz;
        nz = ax * by - ay * bx;
        return nx != 0 || ny != 0 || nz != 0;
    }

    static bool Build(Check check, string name, Action<TestGrid> fill, out List<Quad> quads, out HashSet<Cell> exposed)
    {
        quads = null;
        exposed = null;
        TestGrid grid = new TestGrid();
        fill(grid);
        VoxelFaceField field = new VoxelFaceField();
        if (!grid.Collect(field, 100000))
        {
            check.Fail(name, "collect failed");
            return false;
        }

        field.BeginMerge();
        quads = new List<Quad>();
        if (!field.MergeStep(int.MaxValue, quads) || !field.MergeFinished || field.Consumed != field.Exposed || field.Area != field.Exposed)
        {
            check.Fail(name, "merge exposed " + field.Exposed + " consumed " + field.Consumed + " area " + field.Area);
            return false;
        }

        exposed = new HashSet<Cell>();
        for (int i = 0; i < quads.Count; i++)
        {
            Quad quad = quads[i];
            if (quad.width < 1 || quad.height < 1)
            {
                check.Fail(name, "empty quad");
                return false;
            }

            for (int dv = 0; dv < quad.height; dv++)
            {
                for (int du = 0; du < quad.width; du++)
                {
                    if (!exposed.Add(new Cell(quad.face, quad.plane, quad.u + du, quad.v + dv)))
                    {
                        check.Fail(name, "overlapping quad");
                        return false;
                    }
                }
            }
        }

        HashSet<Cell> brute = grid.BruteExposed();
        if (!exposed.SetEquals(brute))
        {
            check.Fail(name, "coverage greedy " + exposed.Count + " brute " + brute.Count);
            return false;
        }

        VoxelFaceField stepped = new VoxelFaceField();
        if (!grid.Collect(stepped, 100000))
        {
            check.Fail(name, "split collect failed");
            return false;
        }

        stepped.BeginMerge();
        List<Quad> steppedQuads = new List<Quad>();
        int guard = 0;
        while (!stepped.MergeFinished)
        {
            if (!stepped.MergeStep(1, steppedQuads) || ++guard > exposed.Count + 2)
            {
                check.Fail(name, "split merge stalled");
                return false;
            }
        }

        if (stepped.Consumed != stepped.Exposed || stepped.Area != stepped.Exposed || steppedQuads.Count != quads.Count)
        {
            check.Fail(name, "split merge count " + steppedQuads.Count);
            return false;
        }

        return true;
    }

    static void FillOne(TestGrid grid)
    {
        grid.Set(0, 0, 0);
    }

    struct Cell : IEquatable<Cell>
    {
        public readonly int face;
        public readonly int plane;
        public readonly int u;
        public readonly int v;

        public Cell(int face, int plane, int u, int v)
        {
            this.face = face;
            this.plane = plane;
            this.u = u;
            this.v = v;
        }

        public bool Equals(Cell other)
        {
            return face == other.face && plane == other.plane && u == other.u && v == other.v;
        }

        public override bool Equals(object obj)
        {
            return obj is Cell other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = face;
                hash = (hash * 397) ^ plane;
                hash = (hash * 397) ^ u;
                hash = (hash * 397) ^ v;
                return hash;
            }
        }
    }

    sealed class Check
    {
        public readonly StringBuilder Text = new StringBuilder();
        public int Failures;

        public void Pass(string name)
        {
            Text.Append("PASS ").AppendLine(name);
        }

        public void Fail(string name, string detail)
        {
            Failures++;
            Text.Append("FAIL ").Append(name).Append(": ").AppendLine(detail);
        }
    }

    sealed class TestGrid
    {
        readonly Dictionary<long, uint[]> chunks = new Dictionary<long, uint[]>();
        readonly List<long> keys = new List<long>();
        readonly List<int> coords = new List<int>();

        public void Set(int x, int y, int z)
        {
            int chunkX = FloorDiv(x, ChunkSize);
            int chunkY = FloorDiv(y, ChunkSize);
            int chunkZ = FloorDiv(z, ChunkSize);
            long key = PackChunk(chunkX, chunkY, chunkZ);
            if (!chunks.TryGetValue(key, out uint[] bits))
            {
                bits = new uint[WordsForChunk(ChunkSize)];
                chunks.Add(key, bits);
                keys.Add(key);
                coords.Add(chunkX);
                coords.Add(chunkY);
                coords.Add(chunkZ);
            }

            int local = (x - chunkX * ChunkSize) + ChunkSize * ((y - chunkY * ChunkSize) + ChunkSize * (z - chunkZ * ChunkSize));
            WriteOccupied(bits, 0, local);
        }

        public void Fill(int x0, int x1, int y0, int y1, int z0, int z1)
        {
            for (int z = z0; z <= z1; z++)
            {
                for (int y = y0; y <= y1; y++)
                {
                    for (int x = x0; x <= x1; x++)
                        Set(x, y, z);
                }
            }
        }

        public bool Get(int x, int y, int z)
        {
            int chunkX = FloorDiv(x, ChunkSize);
            int chunkY = FloorDiv(y, ChunkSize);
            int chunkZ = FloorDiv(z, ChunkSize);
            if (!chunks.TryGetValue(PackChunk(chunkX, chunkY, chunkZ), out uint[] bits))
                return false;
            int local = (x - chunkX * ChunkSize) + ChunkSize * ((y - chunkY * ChunkSize) + ChunkSize * (z - chunkZ * ChunkSize));
            return ReadOccupied(bits, 0, local);
        }

        public bool Collect(VoxelFaceField field, int maxExposed)
        {
            int words = WordsForChunk(ChunkSize);
            for (int i = 0; i < keys.Count; i++)
            {
                int result = CollectChunk(
                    coords[i * 3],
                    coords[i * 3 + 1],
                    coords[i * 3 + 2],
                    chunks[keys[i]],
                    0,
                    ChunkSize,
                    Get,
                    field,
                    maxExposed);
                if (result < 0)
                    return false;
            }

            return true;
        }

        public HashSet<Cell> BruteExposed()
        {
            HashSet<Cell> cells = new HashSet<Cell>();
            for (int i = 0; i < keys.Count; i++)
            {
                int originX = coords[i * 3] * ChunkSize;
                int originY = coords[i * 3 + 1] * ChunkSize;
                int originZ = coords[i * 3 + 2] * ChunkSize;
                uint[] bits = chunks[keys[i]];
                int volume = ChunkSize * ChunkSize * ChunkSize;
                for (int local = 0; local < volume; local++)
                {
                    if (!ReadOccupied(bits, 0, local))
                        continue;
                    int x = originX + local % ChunkSize;
                    int y = originY + (local / ChunkSize) % ChunkSize;
                    int z = originZ + local / (ChunkSize * ChunkSize);
                    for (int face = 0; face < 6; face++)
                    {
                        int nx = x + (face == 0 ? 1 : face == 1 ? -1 : 0);
                        int ny = y + (face == 2 ? 1 : face == 3 ? -1 : 0);
                        int nz = z + (face == 4 ? 1 : face == 5 ? -1 : 0);
                        if (Get(nx, ny, nz))
                            continue;
                        FaceCoordinates(face, x, y, z, out int plane, out int u, out int v);
                        cells.Add(new Cell(face, plane, u, v));
                    }
                }
            }

            return cells;
        }
    }
}

public sealed class VoxelFaceField
{
    readonly Dictionary<int, HashSet<long>>[] planes = new Dictionary<int, HashSet<long>>[6];
    readonly List<Plane> order = new List<Plane>();
    int planeCursor = -1;

    public int Exposed { get; private set; }
    public int Consumed { get; private set; }
    public long Area { get; private set; }
    public bool MergeFinished { get; private set; }

    public VoxelFaceField()
    {
        for (int face = 0; face < 6; face++)
            planes[face] = new Dictionary<int, HashSet<long>>();
    }

    public bool TryAdd(int face, int x, int y, int z, int maxExposed)
    {
        if (MergeFinished || planeCursor >= 0)
            return false;
        VoxelGreedyMesh.FaceCoordinates(face, x, y, z, out int plane, out int u, out int v);
        Dictionary<int, HashSet<long>> faces = planes[face];
        if (!faces.TryGetValue(plane, out HashSet<long> cells))
        {
            cells = new HashSet<long>();
            faces.Add(plane, cells);
        }

        if (!cells.Add(VoxelGreedyMesh.PackUV(u, v)))
            return true;
        Exposed++;
        return Exposed <= maxExposed;
    }

    public void BeginMerge()
    {
        order.Clear();
        for (int face = 0; face < 6; face++)
        {
            if (planes[face].Count == 0)
                continue;
            int[] ids = new int[planes[face].Count];
            planes[face].Keys.CopyTo(ids, 0);
            Array.Sort(ids);
            for (int i = 0; i < ids.Length; i++)
                order.Add(new Plane(face, ids[i], planes[face][ids[i]]));
        }

        planeCursor = 0;
        MergeFinished = order.Count == 0;
    }

    public bool MergeStep(int cellBudget, List<VoxelGreedyMesh.Quad> quads)
    {
        if (quads == null || planeCursor < 0)
            return false;
        int usedCells = 0;
        while (planeCursor < order.Count && usedCells < cellBudget)
        {
            Plane plane = order[planeCursor];
            if (!plane.Prepared && !plane.Prepare())
                return false;
            if (!plane.Take(cellBudget - usedCells, quads, out int taken))
                return false;
            usedCells += taken;
            Consumed += taken;
            if (!plane.Done)
                return Consumed <= Exposed;
            Area += plane.Area;
            planeCursor++;
        }

        MergeFinished = planeCursor >= order.Count;
        return Consumed <= Exposed;
    }

    sealed class Plane
    {
        public readonly int Face;
        public readonly int PlaneIndex;
        public bool Prepared;
        public bool Done;
        public long Area;
        readonly HashSet<long> cells;
        long[] keys;
        bool[] used;
        Dictionary<long, int> index;
        int cursor;

        public Plane(int face, int plane, HashSet<long> cells)
        {
            Face = face;
            PlaneIndex = plane;
            this.cells = cells;
        }

        public bool Prepare()
        {
            keys = new long[cells.Count];
            cells.CopyTo(keys);
            Array.Sort(keys, CompareKeys);
            used = new bool[keys.Length];
            index = new Dictionary<long, int>(keys.Length);
            for (int i = 0; i < keys.Length; i++)
            {
                if (index.ContainsKey(keys[i]))
                    return false;
                index.Add(keys[i], i);
            }

            Prepared = true;
            Done = keys.Length == 0;
            return true;
        }

        public bool Take(int budget, List<VoxelGreedyMesh.Quad> quads, out int taken)
        {
            taken = 0;
            while (cursor < keys.Length && taken < budget)
            {
                if (used[cursor])
                {
                    cursor++;
                    continue;
                }

                int u = VoxelGreedyMesh.UnpackU(keys[cursor]);
                int v = VoxelGreedyMesh.UnpackV(keys[cursor]);
                int width = 1;
                while (index.TryGetValue(VoxelGreedyMesh.PackUV(u + width, v), out int side) && !used[side])
                    width++;

                int height = 1;
                while (RowFree(u, v + height, width))
                {
                    height++;
                    if (height > keys.Length)
                        return false;
                }

                for (int dv = 0; dv < height; dv++)
                {
                    for (int du = 0; du < width; du++)
                    {
                        int cell = index[VoxelGreedyMesh.PackUV(u + du, v + dv)];
                        if (used[cell])
                            return false;
                        used[cell] = true;
                    }
                }

                int covered = width * height;
                taken += covered;
                Area += covered;
                quads.Add(new VoxelGreedyMesh.Quad
                {
                    face = Face,
                    plane = PlaneIndex,
                    u = u,
                    v = v,
                    width = width,
                    height = height
                });
                cursor++;
            }

            while (cursor < keys.Length && used[cursor])
                cursor++;
            Done = cursor >= keys.Length;
            return true;
        }

        bool RowFree(int u, int v, int width)
        {
            for (int du = 0; du < width; du++)
            {
                if (!index.TryGetValue(VoxelGreedyMesh.PackUV(u + du, v), out int cell) || used[cell])
                    return false;
            }

            return true;
        }

        static int CompareKeys(long a, long b)
        {
            int v = VoxelGreedyMesh.UnpackV(a).CompareTo(VoxelGreedyMesh.UnpackV(b));
            if (v != 0)
                return v;
            return VoxelGreedyMesh.UnpackU(a).CompareTo(VoxelGreedyMesh.UnpackU(b));
        }
    }
}
