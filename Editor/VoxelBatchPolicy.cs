using System;

public static class VoxelBatchPolicy
{
    public const int PackBatch = 6000;
    public const int StampBatch = 16384;
    public const long TestsPerBatch = 1500000L;
    public const long MaxTotalTests = 100000000L;
    public const int MaxChunks = 524288;
    public const long MaxOccupancyBytes = 524288L * 64L * 4L;

    public struct Decision
    {
        public bool accepted;
        public string limit;
        public long actual;
        public long cap;
        public string detail;

        public string Describe()
        {
            if (accepted)
                return string.Empty;
            return "제한: " + limit + ". 예상 " + actual + ", 상한 " + cap + ". " + detail +
                " 배치당 검사 상한 " + TestsPerBatch + "회와는 별개입니다.";
        }
    }

    public static int BatchCount(int inputCount, int batchSize)
    {
        if (inputCount <= 0 || batchSize <= 0)
            return 0;
        return (inputCount + batchSize - 1) / batchSize;
    }

    public static int FloorVoxel(float world, float voxelSize)
    {
        return (int)Math.Floor(world / voxelSize);
    }

    public static int CoveredVoxels(float min, float max, float voxelSize)
    {
        int a = FloorVoxel(min, voxelSize);
        int b = FloorVoxel(max, voxelSize);
        return b >= a ? b - a + 1 : 0;
    }

    public static Decision Admit(long accumulatedTests, long addedTests, int chunkCount, int extraChunks, long maxTests, int maxChunks, long maxBytes)
    {
        long nextChunks = (long)chunkCount + extraChunks;
        long bytes = nextChunks * 64L * 4L;
        if (extraChunks < 0 || addedTests < 0 || nextChunks > maxChunks || bytes > maxBytes)
        {
            return new Decision
            {
                accepted = false,
                limit = "점유 청크 메모리",
                actual = bytes,
                cap = maxBytes,
                detail = "예상 청크 " + nextChunks + ", 청크 상한 " + maxChunks + "."
            };
        }

        if (accumulatedTests > maxTests || addedTests > maxTests - accumulatedTests)
        {
            return new Decision
            {
                accepted = false,
                limit = "전체 누적 검사",
                actual = accumulatedTests + addedTests,
                cap = maxTests,
                detail = "이번 추가 검사 " + addedTests + "회."
            };
        }

        return new Decision { accepted = true };
    }

    public static void AccumulateBatches(int count, int batchSize, int[] sum, Action<int, int[]> addOne)
    {
        if (count <= 0 || sum == null || addOne == null)
            return;
        int size = batchSize < 1 ? 1 : batchSize;
        for (int start = 0; start < count; start += size)
        {
            int end = Math.Min(count, start + size);
            for (int i = start; i < end; i++)
                addOne(i, sum);
        }
    }

    public static bool RunChecks(out string report)
    {
        Check check = new Check();
        CheckLargeInput(check);
        CheckSameGrid(check);
        CheckLimits(check);
        CheckVoxelSize(check);
        report = check.Text.ToString();
        return check.Failures == 0;
    }

    static void CheckLargeInput(Check check)
    {
        const int input = 2000001;
        int batches = BatchCount(input, PackBatch);
        if (batches != 334 || BatchCount(input, PackBatch) * PackBatch < input)
        {
            check.Fail("large-input", "batches " + batches);
            return;
        }

        Decision admitted = Admit(0, 1, 1, 0, MaxTotalTests, MaxChunks, MaxOccupancyBytes);
        if (!admitted.accepted)
        {
            check.Fail("large-input", "count was rejected");
            return;
        }

        check.Pass("large-input");
    }

    static void CheckSameGrid(Check check)
    {
        const int count = 7;
        int[] single = new int[4];
        int[] batched = new int[4];
        AccumulateBatches(count, count, single, AddSample);
        AccumulateBatches(count, 2, batched, AddSample);
        for (int i = 0; i < single.Length; i++)
        {
            if (single[i] != batched[i] || single[i] == 0)
            {
                check.Fail("batch-sum", i + " single " + single[i] + " batched " + batched[i]);
                return;
            }
        }

        if (batched[0] != count)
        {
            check.Fail("batch-boundary", "shared cell " + batched[0]);
            return;
        }

        check.Pass("batch-sum");
    }

    static void AddSample(int index, int[] sum)
    {
        sum[0] += 1;
        sum[1 + index % 3] += index + 1;
    }

    static void CheckLimits(Check check)
    {
        Decision memory = Admit(10, 5, MaxChunks, 1, MaxTotalTests, MaxChunks, MaxOccupancyBytes);
        if (memory.accepted || memory.limit != "점유 청크 메모리" || memory.actual <= memory.cap)
        {
            check.Fail("memory-limit", memory.Describe());
            return;
        }

        Decision tests = Admit(MaxTotalTests - 5, 6, 1, 0, MaxTotalTests, MaxChunks, MaxOccupancyBytes);
        if (tests.accepted || tests.limit != "전체 누적 검사" || tests.actual != MaxTotalTests + 1 || tests.cap != MaxTotalTests)
        {
            check.Fail("test-limit", tests.Describe());
            return;
        }

        Decision inside = Admit(MaxTotalTests - 5, 5, 3, 1, MaxTotalTests, MaxChunks, MaxOccupancyBytes);
        if (!inside.accepted)
        {
            check.Fail("within-limit", inside.Describe());
            return;
        }

        int chunks = 3;
        long accumulated = 10;
        Decision rejected = Admit(accumulated, 6, chunks, 1, 15, MaxChunks, MaxOccupancyBytes);
        if (rejected.accepted || chunks != 3 || accumulated != 10)
        {
            check.Fail("cancel-keeps", "state changed");
            return;
        }

        check.Pass("limits");
    }

    static void CheckVoxelSize(Check check)
    {
        int fine = CoveredVoxels(0f, 1.5f, 0.2f);
        int coarse = CoveredVoxels(0f, 1.5f, 1f);
        if (coarse >= fine || coarse != 2 || fine != 8)
        {
            check.Fail("voxel-size", "fine " + fine + " coarse " + coarse);
            return;
        }

        check.Pass("voxel-size");
    }

    sealed class Check
    {
        public readonly System.Text.StringBuilder Text = new System.Text.StringBuilder();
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
}
