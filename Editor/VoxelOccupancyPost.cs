using System;
using System.Collections.Generic;
using System.Text;

public sealed class VoxelChunkGrid
{
    public const int MinClusterVoxels = 4;
    const int Volume = 64;

    struct Voxel : IEquatable<Voxel>
    {
        public int x, y, z;

        public Voxel(int x, int y, int z)
        {
            this.x = x;
            this.y = y;
            this.z = z;
        }

        public bool Equals(Voxel other)
        {
            return x == other.x && y == other.y && z == other.z;
        }

        public override bool Equals(object obj)
        {
            return obj is Voxel other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return (x * 73856093) ^ (y * 19349663) ^ (z * 83492791);
            }
        }
    }

    readonly Dictionary<long, uint[]> chunks = new Dictionary<long, uint[]>();
    readonly List<long> order = new List<long>();
    readonly Dictionary<long, int> chunkOf = new Dictionary<long, int>();
    readonly int maxChunks;
    readonly List<Voxel> component = new List<Voxel>();
    readonly Queue<Voxel> queue = new Queue<Voxel>();
    Dictionary<long, uint[]> visit;
    Dictionary<long, uint[]> grown;
    List<long> grownOrder;
    int seedChunk;
    int seedLocal;
    int dilateChunk;
    int dilateLocal;
    int erodeChunk;
    int erodeLocal;
    bool componentOpen;
    bool dilateFinished;
    bool erodeFinished;
    Dictionary<long, uint[]> result;
    List<long> resultOrder;

    public int ChunkCount => order.Count;
    public int Occupied { get; private set; }
    public int Removed { get; private set; }
    public int Added { get; private set; }
    public string Error { get; private set; }

    public VoxelChunkGrid(int maxChunks)
    {
        this.maxChunks = maxChunks;
    }

    public bool TryAddChunk(int x, int y, int z, uint[] source, int wordOffset)
    {
        if (!VoxelGreedyMesh.InPackRange(x) || !VoxelGreedyMesh.InPackRange(y) || !VoxelGreedyMesh.InPackRange(z))
        {
            Error = "청크 좌표가 범위를 벗어납니다.";
            return false;
        }

        long key = VoxelGreedyMesh.PackChunk(x, y, z);
        if (chunkOf.ContainsKey(key))
        {
            Error = "같은 청크가 두 번 있습니다.";
            return false;
        }

        if (order.Count >= maxChunks)
        {
            Error = "후처리 청크가 상한 " + maxChunks + "개를 넘습니다.";
            return false;
        }

        uint[] bits = new uint[VoxelGreedyMesh.WordsForChunk(VoxelGreedyMesh.ChunkSize)];
        if (source != null)
        {
            for (int i = 0; i < bits.Length; i++)
                bits[i] = source[wordOffset + i];
            for (int local = 0; local < Volume; local++)
            {
                if (VoxelGreedyMesh.ReadOccupied(bits, 0, local))
                    Occupied++;
            }
        }

        chunkOf.Add(key, order.Count);
        order.Add(key);
        chunks.Add(key, bits);
        return true;
    }

    public bool TryAddPacked(int x, int y, int z)
    {
        if (Contains(chunks, x, y, z))
            return true;
        if (!Set(chunks, order, x, y, z))
            return false;
        Occupied++;
        return true;
    }

    public bool FilterStep(int budget)
    {
        if (visit == null)
            visit = new Dictionary<long, uint[]>();
        int left = budget < 1 ? 1 : budget;
        while (left > 0)
        {
            if (queue.Count > 0)
            {
                Voxel voxel = queue.Dequeue();
                left--;
                if (!VisitNeighbors(voxel))
                    return false;
                continue;
            }

            if (componentOpen)
            {
                FinishComponent();
                continue;
            }

            if (!NextSeed())
                return true;
        }

        return true;
    }

    public bool FilterDone => seedChunk >= order.Count && queue.Count == 0 && !componentOpen;

    public bool DilateStep(int budget)
    {
        if (grown == null)
        {
            grown = new Dictionary<long, uint[]>();
            grownOrder = new List<long>();
        }

        int left = budget < 1 ? 1 : budget;
        while (left > 0 && dilateChunk < order.Count)
        {
            long key = order[dilateChunk];
            uint[] bits = chunks[key];
            if (VoxelGreedyMesh.ReadOccupied(bits, 0, dilateLocal))
            {
                UnpackChunk(key, out int cx, out int cy, out int cz);
                int x = cx * VoxelGreedyMesh.ChunkSize + dilateLocal % VoxelGreedyMesh.ChunkSize;
                int y = cy * VoxelGreedyMesh.ChunkSize + (dilateLocal / VoxelGreedyMesh.ChunkSize) % VoxelGreedyMesh.ChunkSize;
                int z = cz * VoxelGreedyMesh.ChunkSize + dilateLocal / (VoxelGreedyMesh.ChunkSize * VoxelGreedyMesh.ChunkSize);
                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (!Set(grown, grownOrder, x + dx, y + dy, z + dz))
                                return false;
                        }
                    }
                }
            }

            left--;
            dilateLocal++;
            if (dilateLocal >= Volume)
            {
                dilateChunk++;
                dilateLocal = 0;
            }
        }

        if (dilateChunk >= order.Count)
            dilateFinished = true;
        return true;
    }

    public bool DilateDone => dilateFinished;

    public bool ErodeStep(int budget)
    {
        if (!DilateDone || grownOrder == null)
            return false;
        if (result == null)
        {
            result = new Dictionary<long, uint[]>();
            resultOrder = new List<long>();
        }

        int left = budget < 1 ? 1 : budget;
        while (left > 0 && erodeChunk < grownOrder.Count)
        {
            long key = grownOrder[erodeChunk];
            uint[] bits = grown[key];
            if (VoxelGreedyMesh.ReadOccupied(bits, 0, erodeLocal))
            {
                UnpackChunk(key, out int cx, out int cy, out int cz);
                int x = cx * VoxelGreedyMesh.ChunkSize + erodeLocal % VoxelGreedyMesh.ChunkSize;
                int y = cy * VoxelGreedyMesh.ChunkSize + (erodeLocal / VoxelGreedyMesh.ChunkSize) % VoxelGreedyMesh.ChunkSize;
                int z = cz * VoxelGreedyMesh.ChunkSize + erodeLocal / (VoxelGreedyMesh.ChunkSize * VoxelGreedyMesh.ChunkSize);
                if (Covered(x, y, z))
                {
                    if (!Contains(chunks, x, y, z))
                        Added++;
                    if (!Set(result, resultOrder, x, y, z))
                        return false;
                }
            }

            left--;
            erodeLocal++;
            if (erodeLocal >= Volume)
            {
                erodeChunk++;
                erodeLocal = 0;
            }
        }

        if (erodeChunk < grownOrder.Count)
            return true;

        RebuildFromResult();
        erodeFinished = true;
        return true;
    }

    public bool ErodeDone => erodeFinished;

    public void Write(int[] xs, int[] ys, int[] zs, uint[] dest, int words)
    {
        for (int i = 0; i < order.Count; i++)
        {
            UnpackChunk(order[i], out xs[i], out ys[i], out zs[i]);
            uint[] bits = chunks[order[i]];
            for (int w = 0; w < words; w++)
                dest[i * words + w] = bits[w];
        }
    }

    bool NextSeed()
    {
        while (seedChunk < order.Count)
        {
            long key = order[seedChunk];
            uint[] bits = chunks[key];
            while (seedLocal < Volume)
            {
                int local = seedLocal;
                seedLocal++;
                if (!VoxelGreedyMesh.ReadOccupied(bits, 0, local) || Visited(key, local))
                    continue;
                UnpackChunk(key, out int cx, out int cy, out int cz);
                Voxel voxel = new Voxel(
                    cx * VoxelGreedyMesh.ChunkSize + local % VoxelGreedyMesh.ChunkSize,
                    cy * VoxelGreedyMesh.ChunkSize + (local / VoxelGreedyMesh.ChunkSize) % VoxelGreedyMesh.ChunkSize,
                    cz * VoxelGreedyMesh.ChunkSize + local / (VoxelGreedyMesh.ChunkSize * VoxelGreedyMesh.ChunkSize));
                MarkVisited(voxel);
                component.Add(voxel);
                queue.Enqueue(voxel);
                componentOpen = true;
                return true;
            }

            seedChunk++;
            seedLocal = 0;
        }

        return false;
    }

    bool VisitNeighbors(Voxel voxel)
    {
        if (!Enqueue(voxel.x + 1, voxel.y, voxel.z))
            return false;
        if (!Enqueue(voxel.x - 1, voxel.y, voxel.z))
            return false;
        if (!Enqueue(voxel.x, voxel.y + 1, voxel.z))
            return false;
        if (!Enqueue(voxel.x, voxel.y - 1, voxel.z))
            return false;
        if (!Enqueue(voxel.x, voxel.y, voxel.z + 1))
            return false;
        return Enqueue(voxel.x, voxel.y, voxel.z - 1);
    }

    bool Enqueue(int x, int y, int z)
    {
        if (!Contains(chunks, x, y, z) || VisitedVoxel(x, y, z))
            return true;
        Voxel voxel = new Voxel(x, y, z);
        MarkVisited(voxel);
        component.Add(voxel);
        queue.Enqueue(voxel);
        return true;
    }

    void FinishComponent()
    {
        if (component.Count < MinClusterVoxels)
        {
            for (int i = 0; i < component.Count; i++)
            {
                if (Clear(component[i].x, component[i].y, component[i].z))
                {
                    Occupied--;
                    Removed++;
                }
            }
        }

        component.Clear();
        componentOpen = false;
    }

    bool Covered(int x, int y, int z)
    {
        for (int dz = -1; dz <= 1; dz++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (!Contains(grown, x + dx, y + dy, z + dz))
                        return false;
                }
            }
        }

        return true;
    }

    void RebuildFromResult()
    {
        int removedNow = 0;
        for (int i = 0; i < order.Count; i++)
        {
            UnpackChunk(order[i], out int cx, out int cy, out int cz);
            uint[] previous = chunks[order[i]];
            for (int local = 0; local < Volume; local++)
            {
                if (!VoxelGreedyMesh.ReadOccupied(previous, 0, local))
                    continue;
                int x = cx * VoxelGreedyMesh.ChunkSize + local % VoxelGreedyMesh.ChunkSize;
                int y = cy * VoxelGreedyMesh.ChunkSize + (local / VoxelGreedyMesh.ChunkSize) % VoxelGreedyMesh.ChunkSize;
                int z = cz * VoxelGreedyMesh.ChunkSize + local / (VoxelGreedyMesh.ChunkSize * VoxelGreedyMesh.ChunkSize);
                if (!Contains(result, x, y, z))
                    removedNow++;
            }
        }

        chunks.Clear();
        order.Clear();
        chunkOf.Clear();
        int occupied = 0;
        for (int i = 0; i < resultOrder.Count; i++)
        {
            uint[] bits = result[resultOrder[i]];
            bool any = false;
            for (int local = 0; local < Volume; local++)
            {
                if (!VoxelGreedyMesh.ReadOccupied(bits, 0, local))
                    continue;
                any = true;
                occupied++;
            }

            if (!any)
                continue;
            chunkOf.Add(resultOrder[i], order.Count);
            order.Add(resultOrder[i]);
            chunks.Add(resultOrder[i], bits);
        }

        Occupied = occupied;
        Removed += removedNow;
        grown = null;
        grownOrder = null;
        result = null;
        resultOrder = null;
    }

    bool Set(Dictionary<long, uint[]> target, List<long> keys, int x, int y, int z)
    {
        int cx = VoxelGreedyMesh.FloorDiv(x, VoxelGreedyMesh.ChunkSize);
        int cy = VoxelGreedyMesh.FloorDiv(y, VoxelGreedyMesh.ChunkSize);
        int cz = VoxelGreedyMesh.FloorDiv(z, VoxelGreedyMesh.ChunkSize);
        if (!VoxelGreedyMesh.InPackRange(cx) || !VoxelGreedyMesh.InPackRange(cy) || !VoxelGreedyMesh.InPackRange(cz))
        {
            Error = "후처리 좌표가 범위를 벗어납니다.";
            return false;
        }

        long key = VoxelGreedyMesh.PackChunk(cx, cy, cz);
        if (!target.TryGetValue(key, out uint[] bits))
        {
            if (keys.Count >= maxChunks)
            {
                Error = "후처리 청크가 상한 " + maxChunks + "개를 넘습니다. 예상 " + (keys.Count + 1) + ".";
                return false;
            }

            bits = new uint[VoxelGreedyMesh.WordsForChunk(VoxelGreedyMesh.ChunkSize)];
            target.Add(key, bits);
            keys.Add(key);
            if (target == chunks)
                chunkOf[key] = keys.Count - 1;
        }

        int local = Local(x, cx) + VoxelGreedyMesh.ChunkSize * (Local(y, cy) + VoxelGreedyMesh.ChunkSize * Local(z, cz));
        VoxelGreedyMesh.WriteOccupied(bits, 0, local);
        return true;
    }

    bool Clear(int x, int y, int z)
    {
        int cx = VoxelGreedyMesh.FloorDiv(x, VoxelGreedyMesh.ChunkSize);
        int cy = VoxelGreedyMesh.FloorDiv(y, VoxelGreedyMesh.ChunkSize);
        int cz = VoxelGreedyMesh.FloorDiv(z, VoxelGreedyMesh.ChunkSize);
        long key = VoxelGreedyMesh.PackChunk(cx, cy, cz);
        if (!chunks.TryGetValue(key, out uint[] bits))
            return false;
        int local = Local(x, cx) + VoxelGreedyMesh.ChunkSize * (Local(y, cy) + VoxelGreedyMesh.ChunkSize * Local(z, cz));
        int word = local >> 5;
        uint mask = 1u << (local & 31);
        if ((bits[word] & mask) == 0)
            return false;
        bits[word] &= ~mask;
        return true;
    }

    static bool Contains(Dictionary<long, uint[]> target, int x, int y, int z)
    {
        if (target == null)
            return false;
        int cx = VoxelGreedyMesh.FloorDiv(x, VoxelGreedyMesh.ChunkSize);
        int cy = VoxelGreedyMesh.FloorDiv(y, VoxelGreedyMesh.ChunkSize);
        int cz = VoxelGreedyMesh.FloorDiv(z, VoxelGreedyMesh.ChunkSize);
        if (!target.TryGetValue(VoxelGreedyMesh.PackChunk(cx, cy, cz), out uint[] bits))
            return false;
        int local = Local(x, cx) + VoxelGreedyMesh.ChunkSize * (Local(y, cy) + VoxelGreedyMesh.ChunkSize * Local(z, cz));
        return VoxelGreedyMesh.ReadOccupied(bits, 0, local);
    }

    public bool Occupies(int x, int y, int z)
    {
        return Contains(chunks, x, y, z);
    }

    bool VisitedVoxel(int x, int y, int z)
    {
        int cx = VoxelGreedyMesh.FloorDiv(x, VoxelGreedyMesh.ChunkSize);
        int cy = VoxelGreedyMesh.FloorDiv(y, VoxelGreedyMesh.ChunkSize);
        int cz = VoxelGreedyMesh.FloorDiv(z, VoxelGreedyMesh.ChunkSize);
        int local = Local(x, cx) + VoxelGreedyMesh.ChunkSize * (Local(y, cy) + VoxelGreedyMesh.ChunkSize * Local(z, cz));
        return Visited(VoxelGreedyMesh.PackChunk(cx, cy, cz), local);
    }

    bool Visited(long key, int local)
    {
        return visit != null && visit.TryGetValue(key, out uint[] bits) && VoxelGreedyMesh.ReadOccupied(bits, 0, local);
    }

    void MarkVisited(Voxel voxel)
    {
        int cx = VoxelGreedyMesh.FloorDiv(voxel.x, VoxelGreedyMesh.ChunkSize);
        int cy = VoxelGreedyMesh.FloorDiv(voxel.y, VoxelGreedyMesh.ChunkSize);
        int cz = VoxelGreedyMesh.FloorDiv(voxel.z, VoxelGreedyMesh.ChunkSize);
        long key = VoxelGreedyMesh.PackChunk(cx, cy, cz);
        if (!visit.TryGetValue(key, out uint[] bits))
        {
            bits = new uint[VoxelGreedyMesh.WordsForChunk(VoxelGreedyMesh.ChunkSize)];
            visit.Add(key, bits);
        }

        int local = Local(voxel.x, cx) + VoxelGreedyMesh.ChunkSize * (Local(voxel.y, cy) + VoxelGreedyMesh.ChunkSize * Local(voxel.z, cz));
        VoxelGreedyMesh.WriteOccupied(bits, 0, local);
    }

    static int Local(int value, int chunk)
    {
        return value - chunk * VoxelGreedyMesh.ChunkSize;
    }

    static void UnpackChunk(long key, out int x, out int y, out int z)
    {
        x = (int)((key >> 42) & ((1L << 21) - 1)) - VoxelGreedyMesh.PackBias;
        y = (int)((key >> 21) & ((1L << 21) - 1)) - VoxelGreedyMesh.PackBias;
        z = (int)(key & ((1L << 21) - 1)) - VoxelGreedyMesh.PackBias;
    }
}

public static class VoxelOccupancyPost
{
    public static bool RunChecks(out string report)
    {
        Check check = new Check();
        CheckClusters(check);
        CheckWallAndFloor(check);
        CheckDoor(check);
        CheckChunkGap(check);
        report = check.Text.ToString();
        return check.Failures == 0;
    }

    static void CheckClusters(Check check)
    {
        VoxelChunkGrid grid = new VoxelChunkGrid(64);
        Fill(grid, 0, 0, 0, 0, 0, 0);
        Fill(grid, 3, 5, 8, 8, 0, 0);
        Fill(grid, 20, 23, 0, 3, 0, 1);
        int before = grid.Occupied;
        if (!RunFilter(grid) || !grid.FilterDone)
        {
            check.Fail("clusters", grid.Error);
            return;
        }

        if (grid.Occupies(0, 0, 0) || grid.Occupies(3, 8, 0) || grid.Occupies(4, 8, 0))
        {
            check.Fail("clusters", "small component remained");
            return;
        }

        if (!grid.Occupies(20, 0, 0) || !grid.Occupies(23, 3, 1))
        {
            check.Fail("clusters", "furniture removed");
            return;
        }

        int removed = before - grid.Occupied;
        if (removed != 4 || grid.Removed != 4 || grid.Added != 0)
        {
            check.Fail("clusters", "before " + before + " after " + grid.Occupied + " removed " + grid.Removed);
            return;
        }

        check.Pass("clusters");
    }

    static void CheckWallAndFloor(Check check)
    {
        if (!PlaneHoleFills(check, "wall", true))
            return;
        if (!PlaneHoleFills(check, "floor", false))
            return;
        check.Pass("gaps");
    }

    static bool PlaneHoleFills(Check check, string name, bool vertical)
    {
        VoxelChunkGrid grid = new VoxelChunkGrid(128);
        for (int b = 0; b <= 6; b++)
        {
            for (int a = 0; a <= 6; a++)
            {
                if (a == 3 && b == 3)
                    continue;
                bool added = vertical
                    ? grid.TryAddPacked(0, a, b)
                    : grid.TryAddPacked(a, 0, b);
                if (!added)
                {
                    check.Fail(name, grid.Error);
                    return false;
                }
            }
        }

        int before = grid.Occupied;
        if (!RunClose(grid) || grid.Error != null)
        {
            check.Fail(name, grid.Error);
            return false;
        }

        bool hole = vertical ? grid.Occupies(0, 3, 3) : grid.Occupies(3, 0, 3);
        bool outside = vertical ? grid.Occupies(2, 3, 3) : grid.Occupies(3, 2, 3);
        if (!hole || outside)
        {
            check.Fail(name, "hole " + hole + " outside " + outside);
            return false;
        }

        if (grid.Added != 1 || grid.Occupied != before + 1)
        {
            check.Fail(name, "before " + before + " after " + grid.Occupied + " added " + grid.Added + " removed " + grid.Removed);
            return false;
        }

        return true;
    }

    static void CheckDoor(Check check)
    {
        VoxelChunkGrid grid = new VoxelChunkGrid(256);
        for (int z = 0; z <= 8; z++)
        {
            for (int x = 0; x <= 8; x++)
            {
                bool opening = x >= 3 && x <= 6 && z >= 3 && z <= 6;
                if (opening)
                    continue;
                if (!grid.TryAddPacked(x, 0, z))
                {
                    check.Fail("door", grid.Error);
                    return;
                }
            }
        }

        if (!RunClose(grid))
        {
            check.Fail("door", grid.Error);
            return;
        }

        if (grid.Occupies(4, 0, 4) || grid.Occupies(5, 0, 5) || !grid.Occupies(0, 0, 0))
        {
            check.Fail("door", "center " + grid.Occupies(4, 0, 4));
            return;
        }

        check.Pass("door");
    }

    static void CheckChunkGap(Check check)
    {
        VoxelChunkGrid grid = new VoxelChunkGrid(128);
        for (int z = 0; z <= 6; z++)
        {
            for (int x = 0; x <= 8; x++)
            {
                if (x == 4 && z == 3)
                    continue;
                if (!grid.TryAddPacked(x, 0, z))
                {
                    check.Fail("chunk-gap", grid.Error);
                    return;
                }
            }
        }

        int before = grid.Occupied;
        if (!RunClose(grid) || !grid.Occupies(4, 0, 3))
        {
            check.Fail("chunk-gap", grid.Error);
            return;
        }

        if (grid.Occupied != before + 1 || grid.Added != 1)
        {
            check.Fail("chunk-gap", "before " + before + " after " + grid.Occupied + " added " + grid.Added);
            return;
        }

        check.Pass("chunk-gap");
    }

    static bool RunFilter(VoxelChunkGrid grid)
    {
        int guard = 0;
        while (!grid.FilterDone)
        {
            if (!grid.FilterStep(3) || ++guard > 10000)
                return false;
        }

        return true;
    }

    static bool RunClose(VoxelChunkGrid grid)
    {
        int guard = 0;
        while (!grid.DilateDone)
        {
            if (!grid.DilateStep(5) || ++guard > 100000)
                return false;
        }

        guard = 0;
        while (!grid.ErodeDone)
        {
            if (!grid.ErodeStep(5) || ++guard > 100000)
                return false;
        }

        return true;
    }

    static void Fill(VoxelChunkGrid grid, int x0, int x1, int y0, int y1, int z0, int z1)
    {
        for (int z = z0; z <= z1; z++)
        {
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                    grid.TryAddPacked(x, y, z);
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
            Text.Append("FAIL ").Append(name).Append(": ").AppendLine(detail ?? string.Empty);
        }
    }
}
