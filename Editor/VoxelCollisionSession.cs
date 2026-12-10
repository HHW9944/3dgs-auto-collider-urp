using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using GsPhysicsToolkit.Core;
using GsPhysicsToolkit.Physics;
using Unity.Collections;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Rendering;

public class VoxelCollisionSession
{
    const int ChunkSize = 4;
    const int ChunkVolume = 64;
    const int ChunkWords = 2;
    const int MaxChunks = 524288;
    const long MaxOccupancyBytes = (long)MaxChunks * ChunkVolume * 4L;
    const int MaxVoxelsPerGaussian = 32768;
    const int MaxChunksPerGaussian = 256;
    const long MaxVoxelTests = 100000000L;
    const int MaxPreviewQuads = 1200000;
    const int MaxStampsPerBatch = 16384;
    const int PackPerFrame = 6000;
    const int IndexPerFrame = 20000;
    const int EmitGaussianBudget = 2000;
    const long TestsPerFrame = 1500000L;
    const int ReadbackUintsPerFrame = 1000000;
    const int FaceChunksPerFrame = 2048;
    const int ThreadGroupSize = 64;
    const int MaxThreadGroups = 65535;
    const float CutoffSigma = 3f;
    const float ContributionScale = 1000f;
    const float MinOpacityQuantum = 0.0005f;
    const float MinAxisLengthSqr = 1e-12f;
    const int PackBias = 1 << 20;
    const int PackMask = (1 << 21) - 1;

    enum Phase
    {
        Pack,
        Index,
        Allocate,
        Clear,
        Emit,
        BatchFence,
        Readback,
        CountFaces,
        FillMesh,
        Commit
    }

    enum PrepareResult
    {
        Skip,
        Ready,
        Fatal
    }

    enum FenceKind
    {
        AfterClear,
        AfterBatch
    }

    struct ChunkSpan
    {
        public int cx, cy, cz;
        public int minX, minY, minZ;
        public int maxX, maxY, maxZ;
        public int tests;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct Int4
    {
        public int x, y, z, w;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct GaussianStamp
    {
        public Vector4 position;
        public Vector4 axisA;
        public Vector4 axisB;
        public Vector4 axisC;
        public Int4 cellMin;
        public Int4 cellMax;
    }

    static readonly Vector3[] FaceCorners =
    {
        new Vector3(1, 0, 0), new Vector3(1, 1, 0), new Vector3(1, 1, 1), new Vector3(1, 0, 1),
        new Vector3(0, 0, 0), new Vector3(0, 0, 1), new Vector3(0, 1, 1), new Vector3(0, 1, 0),
        new Vector3(0, 1, 0), new Vector3(1, 1, 0), new Vector3(1, 1, 1), new Vector3(0, 1, 1),
        new Vector3(0, 0, 0), new Vector3(0, 0, 1), new Vector3(1, 0, 1), new Vector3(1, 0, 0),
        new Vector3(0, 0, 1), new Vector3(1, 0, 1), new Vector3(1, 1, 1), new Vector3(0, 1, 1),
        new Vector3(0, 0, 0), new Vector3(0, 1, 0), new Vector3(1, 1, 0), new Vector3(1, 0, 0)
    };

    static VoxelCollisionSession current;

    public static bool IsRunning => current != null && !current.closed;
    public static float Progress => current == null ? 0f : current.progress;
    public static string Status => current == null ? string.Empty : current.status;
    public static long TotalTests => current == null ? 0 : current.estimatedTests;
    public static long BatchTests => current == null ? 0 : current.lastBatchTests;
    public static long AllocatedBytes => current == null ? 0 : current.allocatedBytes;

    readonly GaussianPhysicsObject target;
    readonly Matrix4x4 rendererWorld;
    readonly ComputeShader shader;
    readonly float voxelSize;
    readonly float threshold;
    readonly EditorApplication.CallbackFunction tick;

    Phase phase;
    bool closed;
    bool ticking;
    bool discard;
    bool sliceInFlight;
    bool pendingError;
    string pendingMessage;
    int requestId;
    int activeRequest;
    float progress;
    string status = "복셀 계산을 준비합니다.";

    Vector3[] positions;
    Vector3[] axes;
    Color[] colors;
    bool hasOpacity;
    int packIndex;
    int indexCursor;
    int emitCursor;
    int clearIndex;
    int chunkCount;
    int occupancyLength;
    int surfaceCursor;
    int faceCount;
    int quadCursor;
    int thresholdUnits;
    int occupiedCount;
    int nextSliceOffset;
    int skippedOpacity;
    int skippedOversized;
    int skippedInvalid;
    int opacityKernel;
    long estimatedTests;
    long scheduledTests;
    long lastBatchTests;
    long allocatedBytes;
    long peakBytes;
    Vector3 emitMu;
    Vector3 emitAxisA;
    Vector3 emitAxisB;
    Vector3 emitAxisC;
    float emitOpacity;
    ChunkSpan[] scratch;
    int scratchCount;
    long scratchTests;
    HashSet<long> chunkSet;
    long[] chunkKeys;
    Vector3Int[] coords;
    Dictionary<long, int> chunkLookup;
    uint[] chunkBits;
    Vector3[] verts;
    int[] tris;
    Vector3 chunkBoundsMin;
    Vector3 chunkBoundsMax;
    bool hasChunkBounds;
    GaussianStamp[] stamps;
    ComputeBuffer stampBuffer;
    ComputeBuffer occupancyBuffer;
    uint[] zeroBlock;
    FenceKind fenceKind;

    VoxelCollisionSession(GaussianPhysicsObject target, Matrix4x4 rendererWorld, float voxelSize, float threshold, ComputeShader shader)
    {
        this.target = target;
        this.rendererWorld = rendererWorld;
        this.voxelSize = voxelSize;
        this.threshold = threshold;
        this.shader = shader;
        tick = Tick;
    }

    public static void Start(
        GaussianPhysicsObject target,
        SplatData splatData,
        Matrix4x4 rendererWorld,
        float voxelSize,
        float threshold,
        ComputeShader shader)
    {
        if (IsRunning)
        {
            Debug.LogWarning("[VoxelCollision] 이미 복셀 계산이 진행 중입니다. 기존 결과를 유지합니다.");
            return;
        }

        if (!RunSyntheticCheck(shader))
            return;

        VoxelCollisionSession session = new VoxelCollisionSession(target, rendererWorld, voxelSize, threshold, shader);
        if (!session.Validate(splatData))
            return;

        current = session;
        EditorApplication.update += session.tick;
    }

    public static void Cancel()
    {
        current?.CancelInternal();
    }

    bool Validate(SplatData splatData)
    {
        if (!SystemInfo.supportsAsyncGPUReadback)
        {
            Debug.LogError("[VoxelCollision] 이 그래픽 장치에서는 GPU 결과를 대기 없이 읽을 수 없습니다. 기존 결과를 유지합니다.");
            return false;
        }

        if (shader == null || !shader.HasKernel("CSOpacity") || !shader.HasKernel("CSClear"))
        {
            Debug.LogError("[VoxelCollision] 점유 커널이 없습니다. 기존 결과를 유지합니다.");
            return false;
        }

        if (Marshal.SizeOf<GaussianStamp>() != 96)
        {
            Debug.LogError("[VoxelCollision] GPU 구조체 크기가 96바이트가 아닙니다. 기존 결과를 유지합니다.");
            return false;
        }

        if (!GaussianWorldPose.IsUniformSimilarity(rendererWorld, out string poseReason))
        {
            Debug.LogError("[VoxelCollision] " + poseReason + " 기존 결과를 유지합니다.");
            return false;
        }

        if (splatData == null || splatData.Positions == null || splatData.Positions.Length == 0 || splatData.Axes == null)
        {
            Debug.LogError("[VoxelCollision] SplatData 위치 또는 축이 없습니다. 기존 결과를 유지합니다.");
            return false;
        }

        if (float.IsNaN(voxelSize) || float.IsInfinity(voxelSize) || voxelSize < 0.01f)
        {
            Debug.LogError("[VoxelCollision] Voxel Size는 0.01 이상이어야 합니다. 값은 바꾸지 않았습니다. 기존 결과를 유지합니다.");
            return false;
        }

        if (float.IsNaN(threshold) || float.IsInfinity(threshold) || threshold <= 0f)
        {
            Debug.LogError("[VoxelCollision] Voxel Opacity Threshold는 0보다 커야 합니다. 기존 결과를 유지합니다.");
            return false;
        }

        positions = splatData.Positions;
        axes = splatData.Axes;
        colors = splatData.Colors;
        hasOpacity = colors != null && colors.Length >= positions.Length;

        scratch = new ChunkSpan[MaxChunksPerGaussian];
        chunkSet = new HashSet<long>();
        opacityKernel = shader.FindKernel("CSOpacity");
        if (opacityKernel < 0)
        {
            Debug.LogError("[VoxelCollision] CSOpacity 커널 인덱스를 찾지 못했습니다. 기존 결과를 유지합니다.");
            return false;
        }

        return true;
    }

    void Tick()
    {
        if (closed || ticking)
            return;

        ticking = true;
        try
        {
            if (target == null)
            {
                Fail("대상 오브젝트가 없습니다. 기존 결과를 유지합니다.");
                return;
            }

            if (discard && !sliceInFlight)
            {
                FinishPending();
                return;
            }

            switch (phase)
            {
                case Phase.Pack:
                    PackSlice();
                    break;
                case Phase.Index:
                    IndexSlice();
                    break;
                case Phase.Allocate:
                    Allocate();
                    break;
                case Phase.Clear:
                    ClearSlice();
                    break;
                case Phase.Emit:
                    EmitSlice();
                    break;
                case Phase.BatchFence:
                    status = sliceInFlight
                        ? "GPU 배치가 끝나기를 확인합니다. 전체 검사 " + estimatedTests + "회 중 " + scheduledTests + "회 진행. 이번 배치 검사 " + lastBatchTests + "회. 할당 " + Megabytes(allocatedBytes) + "MB"
                        : status;
                    progress = 0.4f + 0.32f * emitCursor / Mathf.Max(positions.Length, 1);
                    break;
                case Phase.Readback:
                    ReadbackSlice();
                    break;
                case Phase.CountFaces:
                    CountSlice();
                    break;
                case Phase.FillMesh:
                    FillSlice();
                    break;
                case Phase.Commit:
                    Commit();
                    break;
            }

            if (!closed)
                InternalEditorUtility.RepaintAllViews();
        }
        catch (Exception error)
        {
            Fail("복셀 계산에 실패했습니다. 기존 결과를 유지합니다. " + error.Message);
        }
        finally
        {
            ticking = false;
        }
    }

    void PackSlice()
    {
        int count = positions.Length;
        int end = Mathf.Min(count, packIndex + PackPerFrame);
        for (int i = packIndex; i < end; i++)
        {
            PrepareResult result = Prepare(i);
            if (result == PrepareResult.Fatal)
                return;
            if (result != PrepareResult.Ready)
            {
                packIndex = i + 1;
                continue;
            }

            int extra = 0;
            for (int c = 0; c < scratchCount; c++)
            {
                if (!chunkSet.Contains(Pack(scratch[c].cx, scratch[c].cy, scratch[c].cz)))
                    extra++;
            }

            VoxelBatchPolicy.Decision decision = VoxelBatchPolicy.Admit(
                estimatedTests,
                scratchTests,
                chunkSet.Count,
                extra,
                MaxVoxelTests,
                MaxChunks,
                MaxOccupancyBytes);
            if (!decision.accepted)
            {
                Fail(decision.Describe() + " Voxel Size는 바꾸지 않았습니다. 기존 결과를 유지합니다.");
                return;
            }

            for (int c = 0; c < scratchCount; c++)
                chunkSet.Add(Pack(scratch[c].cx, scratch[c].cy, scratch[c].cz));
            estimatedTests += scratchTests;
            packIndex = i + 1;
        }

        packIndex = end;
        allocatedBytes = (long)chunkSet.Count * ChunkVolume * 4L;
        progress = 0.02f + 0.28f * packIndex / Mathf.Max(count, 1);
        status = "영향 청크를 모읍니다. 입력 " + count + "개 중 " + packIndex +
            "개. 이번 배치 최대 " + PackPerFrame + "개. 전체 누적 검사 " + estimatedTests +
            "회. 배치당 검사 상한 " + TestsPerFrame + "회. 예상 할당 " + Megabytes(allocatedBytes) + "MB. 청크 " + chunkSet.Count;
        if (packIndex < count)
            return;

        if (chunkSet.Count == 0)
        {
            Fail("유효한 Gaussian이 없습니다. 기존 결과를 유지합니다.");
            return;
        }

        chunkCount = chunkSet.Count;
        chunkKeys = new long[chunkCount];
        chunkSet.CopyTo(chunkKeys);
        chunkSet = null;
        coords = new Vector3Int[chunkCount];
        chunkLookup = new Dictionary<long, int>(chunkCount);
        indexCursor = 0;
        phase = Phase.Index;
    }

    void IndexSlice()
    {
        int end = Mathf.Min(chunkCount, indexCursor + IndexPerFrame);
        for (int i = indexCursor; i < end; i++)
        {
            Unpack(chunkKeys[i], out int x, out int y, out int z);
            coords[i] = new Vector3Int(x, y, z);
            chunkLookup.Add(chunkKeys[i], i);
            Vector3 min = new Vector3(x, y, z) * (ChunkSize * voxelSize);
            Vector3 max = min + Vector3.one * (ChunkSize * voxelSize);
            if (!hasChunkBounds)
            {
                chunkBoundsMin = min;
                chunkBoundsMax = max;
                hasChunkBounds = true;
            }
            else
            {
                chunkBoundsMin = Vector3.Min(chunkBoundsMin, min);
                chunkBoundsMax = Vector3.Max(chunkBoundsMax, max);
            }
        }

        indexCursor = end;
        progress = 0.3f + 0.06f * indexCursor / Mathf.Max(chunkCount, 1);
        status = "청크 인덱스를 만듭니다. 전체 " + chunkCount + "개 중 " + indexCursor + "개. 예상 할당 " + Megabytes(allocatedBytes) + "MB";
        if (indexCursor >= chunkCount)
            phase = Phase.Allocate;
    }

    void Allocate()
    {
        occupancyLength = chunkCount * ChunkVolume;
        long occupancyBytes = (long)occupancyLength * sizeof(uint);
        long stampBytes = (long)MaxStampsPerBatch * Marshal.SizeOf<GaussianStamp>();
        if (occupancyBytes <= 0 || occupancyBytes > MaxOccupancyBytes)
        {
            Fail("점유 버퍼가 상한 " + Megabytes(MaxOccupancyBytes) + "MB를 넘습니다. 기존 결과를 유지합니다.");
            return;
        }

        occupancyBuffer = new ComputeBuffer(occupancyLength, sizeof(uint));
        stampBuffer = new ComputeBuffer(MaxStampsPerBatch, Marshal.SizeOf<GaussianStamp>());
        stamps = new GaussianStamp[MaxStampsPerBatch];
        allocatedBytes = occupancyBytes + stampBytes;
        peakBytes = allocatedBytes;
        clearIndex = 0;
        phase = Phase.Clear;
        status = "청크 버퍼를 비웁니다. 할당 " + Megabytes(allocatedBytes) + "MB. 청크 " + chunkCount;
    }

    void ClearSlice()
    {
        if (zeroBlock == null)
            zeroBlock = new uint[65536];

        int count = Mathf.Min(occupancyLength - clearIndex, zeroBlock.Length);
        occupancyBuffer.SetData(zeroBlock, 0, clearIndex, count);
        clearIndex += count;
        progress = 0.37f + 0.04f * clearIndex / Mathf.Max(occupancyLength, 1);
        status = "점유 버퍼를 0으로 올립니다. 전체 " + occupancyLength + "칸 중 " + clearIndex + "칸. 이번 배치 " + count + "칸. 할당 " + Megabytes(allocatedBytes) + "MB";
        if (clearIndex < occupancyLength)
            return;

        phase = Phase.Emit;
    }

    void EmitSlice()
    {
        if (emitCursor >= positions.Length)
        {
            BeginReadback();
            return;
        }

        int batchStamps = 0;
        long batchTests = 0;
        int scanned = 0;
        while (emitCursor < positions.Length && scanned < EmitGaussianBudget)
        {
            PrepareResult result = Prepare(emitCursor);
            if (result == PrepareResult.Fatal)
                return;
            scanned++;
            if (result != PrepareResult.Ready)
            {
                emitCursor++;
                continue;
            }

            if (batchStamps > 0 && (batchStamps + scratchCount > MaxStampsPerBatch || batchTests + scratchTests > TestsPerFrame))
                break;

            if (!WriteStamps(batchStamps))
                return;
            batchStamps += scratchCount;
            batchTests += scratchTests;
            emitCursor++;
            if (batchStamps >= MaxStampsPerBatch || batchTests >= TestsPerFrame)
                break;
        }

        lastBatchTests = batchTests;
        if (batchStamps == 0)
        {
            status = "점유를 계산합니다. 전체 검사 " + estimatedTests + "회 중 " + scheduledTests + "회 진행. 이번 배치 검사 0회";
            if (emitCursor >= positions.Length)
                BeginReadback();
            return;
        }

        stampBuffer.SetData(stamps, 0, 0, batchStamps);
        BindOpacity(batchStamps);
        int groups = Mathf.CeilToInt(batchStamps / (float)ThreadGroupSize);
        if (!DispatchChecked(opacityKernel, groups))
            return;
        scheduledTests += batchTests;
        progress = 0.42f + 0.3f * emitCursor / Mathf.Max(positions.Length, 1);
        status = "점유를 계산합니다. 전체 검사 " + estimatedTests + "회 중 " + scheduledTests +
            "회 진행. 이번 배치 Gaussian " + scanned + "개, 검사 " + batchTests + "회. 할당 " + Megabytes(allocatedBytes) + "MB";
        fenceKind = FenceKind.AfterBatch;
        RequestFence();
    }

    void BeginReadback()
    {
        chunkBits = new uint[chunkCount * ChunkWords];
        thresholdUnits = Mathf.Max(1, Mathf.RoundToInt(threshold * ContributionScale));
        occupiedCount = 0;
        nextSliceOffset = 0;
        phase = Phase.Readback;
        ReleaseStampBuffer();
    }

    void ReadbackSlice()
    {
        if (sliceInFlight)
        {
            status = "GPU 결과를 읽습니다. 전체 " + occupancyLength + "칸 중 " + nextSliceOffset + "칸. 할당 " + Megabytes(allocatedBytes) + "MB";
            progress = 0.74f + 0.08f * nextSliceOffset / Mathf.Max(occupancyLength, 1);
            return;
        }

        if (nextSliceOffset >= occupancyLength)
        {
            ReleaseOccupancy();
            surfaceCursor = 0;
            faceCount = 0;
            phase = Phase.CountFaces;
            return;
        }

        RequestRead(nextSliceOffset);
    }

    void CountSlice()
    {
        int start = surfaceCursor;
        if (!WalkSurface(FaceChunksPerFrame, false))
            return;
        progress = 0.83f + 0.07f * surfaceCursor / Mathf.Max(chunkCount, 1);
        status = "노출면을 셉니다. 전체 청크 " + chunkCount + "개 중 " + surfaceCursor + "개. 이번 배치 청크 " +
            (surfaceCursor - start) + "개, 누적 노출면 " + faceCount;
        if (surfaceCursor < chunkCount)
            return;
        if (faceCount == 0)
        {
            phase = Phase.Commit;
            return;
        }

        verts = new Vector3[faceCount * 4];
        tris = new int[faceCount * 6];
        surfaceCursor = 0;
        quadCursor = 0;
        phase = Phase.FillMesh;
    }

    void FillSlice()
    {
        int startQuads = quadCursor;
        if (!WalkSurface(FaceChunksPerFrame, true))
            return;
        progress = 0.9f + 0.08f * quadCursor / Mathf.Max(faceCount, 1);
        status = "노출면을 기록합니다. 전체 " + faceCount + "면 중 " + quadCursor + "면. 이번 배치 " + (quadCursor - startQuads) + "면";
        if (surfaceCursor < chunkCount)
            return;
        phase = Phase.Commit;
    }

    void Commit()
    {
        if (target == null)
        {
            Fail("대상 오브젝트가 없습니다. 기존 결과를 유지합니다.");
            return;
        }

        if (faceCount > 0 && quadCursor != faceCount)
        {
            Fail("노출면 수가 일치하지 않습니다. 기존 결과를 유지합니다.");
            return;
        }

        Mesh mesh = null;
        if (faceCount > 0 && verts != null && tris != null)
        {
            mesh = new Mesh { name = "VoxelCollisionPreview", hideFlags = HideFlags.HideAndDontSave };
            mesh.indexFormat = verts.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            mesh.SetVertices(verts);
            mesh.SetTriangles(tris, 0);
            Vector3 size = chunkBoundsMax - chunkBoundsMin;
            mesh.bounds = new Bounds((chunkBoundsMin + chunkBoundsMax) * 0.5f, size);
        }

        Mesh previousMesh = target.gaussianVoxelPreviewMesh;
        long persistent = (long)coords.Length * 12L + (long)chunkBits.Length * 4L;
        if (verts != null)
            persistent += (long)verts.Length * 12L + (long)tris.Length * 4L;

        target.gaussianVoxelOrigin = Vector3.zero;
        target.gaussianVoxelGrid = Vector3Int.zero;
        target.gaussianVoxelOccupied = occupiedCount;
        target.gaussianVoxelPreviewCount = faceCount;
        target.gaussianVoxelPreviewFlats = null;
        target.gaussianVoxelOccupancyBits = null;
        target.gaussianVoxelPreviewIsPartial = false;
        target.gaussianVoxelBakedSize = voxelSize;
        target.gaussianVoxelBakedThreshold = threshold;
        target.gaussianVoxelChunkSize = ChunkSize;
        target.gaussianVoxelChunkCount = chunkCount;
        target.gaussianVoxelChunkCoords = coords;
        target.gaussianVoxelChunkBits = chunkBits;
        target.gaussianVoxelExposedFaces = faceCount;
        target.gaussianVoxelAllocatedBytes = persistent;
        target.gaussianVoxelTotalTests = estimatedTests;
        target.gaussianVoxelPreviewMesh = mesh;
        coords = null;
        chunkBits = null;
        verts = null;
        tris = null;

        if (previousMesh != null)
        {
            if (Application.isPlaying)
                UnityEngine.Object.Destroy(previousMesh);
            else
                UnityEngine.Object.DestroyImmediate(previousMesh);
        }

        pendingError = false;
        pendingMessage =
            "점유 " + occupiedCount +
            ", 청크 " + chunkCount +
            ", 노출면 " + faceCount +
            ", VoxelSize " + voxelSize.ToString("F4") +
            ", 임계값 " + threshold.ToString("F3") +
            ", 전체 검사 " + estimatedTests +
            ", 진행 검사 " + scheduledTests +
            ", 배치 상한 검사 " + TestsPerFrame +
            ", GPU 할당 " + Megabytes(peakBytes) + "MB" +
            ", 저장 " + Megabytes(persistent) + "MB" +
            ", 불투명도제외 " + skippedOpacity +
            ", AABB초과 " + skippedOversized +
            ", 무효 " + skippedInvalid +
            ". 입력 " + positions.Length + "개를 배치 " + PackPerFrame +
            "개와 GPU 스탬프 " + MaxStampsPerBatch +
            "개씩 같은 점유 격자에 누적한 뒤 임계값을 적용했습니다. 청크 " + ChunkSize +
            "³만 할당했습니다. 미리보기는 노출면 전체이고 내부는 그리지 않습니다. Collider는 만들지 않았습니다.";
        PublishPending();
        Close();
    }

    bool WalkSurface(int chunkBudget, bool write)
    {
        int end = Mathf.Min(chunkCount, surfaceCursor + chunkBudget);
        for (int chunkIndex = surfaceCursor; chunkIndex < end; chunkIndex++)
        {
            Vector3Int coord = coords[chunkIndex];
            for (int local = 0; local < ChunkVolume; local++)
            {
                if (!BitSet(chunkIndex, local))
                    continue;

                int lx = local % ChunkSize;
                int ly = (local / ChunkSize) % ChunkSize;
                int lz = local / (ChunkSize * ChunkSize);
                for (int face = 0; face < 6; face++)
                {
                    if (NeighborOccupied(coord.x, coord.y, coord.z, lx, ly, lz, face))
                        continue;
                    if (!write)
                    {
                        faceCount++;
                        if (faceCount > MaxPreviewQuads)
                        {
                            Fail("노출면이 상한 " + MaxPreviewQuads + "개를 넘습니다. 일부만 그리면 구멍처럼 보이므로 미리보기를 만들지 않았습니다. Voxel Size를 키우세요. 값은 바꾸지 않았습니다. 기존 결과를 유지합니다.");
                            return false;
                        }
                    }
                    else
                    {
                        WriteQuad(coord.x * ChunkSize + lx, coord.y * ChunkSize + ly, coord.z * ChunkSize + lz, face);
                        quadCursor++;
                    }
                }
            }
        }

        surfaceCursor = end;
        return true;
    }

    void WriteQuad(int voxelX, int voxelY, int voxelZ, int face)
    {
        int vertex = quadCursor * 4;
        int triangle = quadCursor * 6;
        Vector3 origin = new Vector3(voxelX, voxelY, voxelZ) * voxelSize;
        int corner = face * 4;
        verts[vertex] = origin + FaceCorners[corner] * voxelSize;
        verts[vertex + 1] = origin + FaceCorners[corner + 1] * voxelSize;
        verts[vertex + 2] = origin + FaceCorners[corner + 2] * voxelSize;
        verts[vertex + 3] = origin + FaceCorners[corner + 3] * voxelSize;
        tris[triangle] = vertex;
        tris[triangle + 1] = vertex + 1;
        tris[triangle + 2] = vertex + 2;
        tris[triangle + 3] = vertex;
        tris[triangle + 4] = vertex + 2;
        tris[triangle + 5] = vertex + 3;
    }

    bool NeighborOccupied(int cx, int cy, int cz, int lx, int ly, int lz, int face)
    {
        int dx = face == 0 ? 1 : face == 1 ? -1 : 0;
        int dy = face == 2 ? 1 : face == 3 ? -1 : 0;
        int dz = face == 4 ? 1 : face == 5 ? -1 : 0;
        int nx = lx + dx;
        int ny = ly + dy;
        int nz = lz + dz;
        int ncx = cx;
        int ncy = cy;
        int ncz = cz;
        if (nx < 0) { nx = ChunkSize - 1; ncx--; }
        else if (nx >= ChunkSize) { nx = 0; ncx++; }
        if (ny < 0) { ny = ChunkSize - 1; ncy--; }
        else if (ny >= ChunkSize) { ny = 0; ncy++; }
        if (nz < 0) { nz = ChunkSize - 1; ncz--; }
        else if (nz >= ChunkSize) { nz = 0; ncz++; }
        return IsOccupied(ncx, ncy, ncz, nx, ny, nz);
    }

    bool IsOccupied(int cx, int cy, int cz, int lx, int ly, int lz)
    {
        if (!InPackRange(cx) || !InPackRange(cy) || !InPackRange(cz))
            return false;
        if (!chunkLookup.TryGetValue(Pack(cx, cy, cz), out int chunkIndex))
            return false;
        int local = lx + ChunkSize * (ly + ChunkSize * lz);
        return BitSet(chunkIndex, local);
    }

    bool BitSet(int chunkIndex, int local)
    {
        int word = chunkIndex * ChunkWords + (local >> 5);
        return (chunkBits[word] & (1u << (local & 31))) != 0;
    }

    PrepareResult Prepare(int index)
    {
        scratchCount = 0;
        scratchTests = 0;
        if (!TryAxes(index, out Vector3 axisA, out Vector3 axisB, out Vector3 axisC))
        {
            skippedInvalid++;
            return PrepareResult.Skip;
        }

        Vector3 localPosition = positions[index];
        if (!IsFinite(localPosition) || !IsFinite(axisA) || !IsFinite(axisB) || !IsFinite(axisC))
        {
            skippedInvalid++;
            return PrepareResult.Skip;
        }

        float opacity = hasOpacity ? colors[index].a : 1f;
        if (float.IsNaN(opacity) || float.IsInfinity(opacity) || opacity < MinOpacityQuantum)
        {
            skippedOpacity++;
            return PrepareResult.Skip;
        }

        GaussianWorldPose.ToWorldGaussian(rendererWorld, localPosition, axisA, axisB, axisC, out Vector3 mu, out axisA, out axisB, out axisC);
        if (!IsFinite(mu) || !IsFinite(axisA) || !IsFinite(axisB) || !IsFinite(axisC)
            || axisA.sqrMagnitude <= MinAxisLengthSqr || axisB.sqrMagnitude <= MinAxisLengthSqr || axisC.sqrMagnitude <= MinAxisLengthSqr)
        {
            skippedInvalid++;
            return PrepareResult.Skip;
        }

        Vector3 radius = EllipsoidRadius(axisA, axisB, axisC, CutoffSigma);
        if (!IsFinite(radius))
        {
            skippedInvalid++;
            return PrepareResult.Skip;
        }

        if (!BuildScratch(mu - radius, mu + radius))
        {
            skippedOversized++;
            return PrepareResult.Skip;
        }

        emitMu = mu;
        emitAxisA = axisA;
        emitAxisB = axisB;
        emitAxisC = axisC;
        emitOpacity = opacity;
        return PrepareResult.Ready;
    }

    bool BuildScratch(Vector3 aabbMin, Vector3 aabbMax)
    {
        int minX = VoxelBatchPolicy.FloorVoxel(aabbMin.x, voxelSize);
        int minY = VoxelBatchPolicy.FloorVoxel(aabbMin.y, voxelSize);
        int minZ = VoxelBatchPolicy.FloorVoxel(aabbMin.z, voxelSize);
        int maxX = VoxelBatchPolicy.FloorVoxel(aabbMax.x, voxelSize);
        int maxY = VoxelBatchPolicy.FloorVoxel(aabbMax.y, voxelSize);
        int maxZ = VoxelBatchPolicy.FloorVoxel(aabbMax.z, voxelSize);
        if (maxX < minX || maxY < minY || maxZ < minZ)
            return false;

        int c0x = FloorDiv(minX, ChunkSize);
        int c0y = FloorDiv(minY, ChunkSize);
        int c0z = FloorDiv(minZ, ChunkSize);
        int c1x = FloorDiv(maxX, ChunkSize);
        int c1y = FloorDiv(maxY, ChunkSize);
        int c1z = FloorDiv(maxZ, ChunkSize);
        int spanX = c1x - c0x + 1;
        int spanY = c1y - c0y + 1;
        int spanZ = c1z - c0z + 1;
        if (spanX <= 0 || spanY <= 0 || spanZ <= 0 || spanX > MaxChunksPerGaussian || spanY > MaxChunksPerGaussian || spanZ > MaxChunksPerGaussian)
            return false;
        if ((long)spanX * spanY > MaxChunksPerGaussian || (long)spanX * spanY * spanZ > MaxChunksPerGaussian)
            return false;

        for (int cz = c0z; cz <= c1z; cz++)
        {
            for (int cy = c0y; cy <= c1y; cy++)
            {
                for (int cx = c0x; cx <= c1x; cx++)
                {
                    if (!InPackRange(cx) || !InPackRange(cy) || !InPackRange(cz))
                        return false;

                    int chunkMinX = cx * ChunkSize;
                    int chunkMinY = cy * ChunkSize;
                    int chunkMinZ = cz * ChunkSize;
                    int localMinX = Mathf.Max(minX, chunkMinX) - chunkMinX;
                    int localMinY = Mathf.Max(minY, chunkMinY) - chunkMinY;
                    int localMinZ = Mathf.Max(minZ, chunkMinZ) - chunkMinZ;
                    int localMaxX = Mathf.Min(maxX, chunkMinX + ChunkSize - 1) - chunkMinX;
                    int localMaxY = Mathf.Min(maxY, chunkMinY + ChunkSize - 1) - chunkMinY;
                    int localMaxZ = Mathf.Min(maxZ, chunkMinZ + ChunkSize - 1) - chunkMinZ;
                    if (localMinX > localMaxX || localMinY > localMaxY || localMinZ > localMaxZ)
                        continue;

                    long tests = (long)(localMaxX - localMinX + 1) * (localMaxY - localMinY + 1) * (localMaxZ - localMinZ + 1);
                    if (tests <= 0 || scratchTests > MaxVoxelsPerGaussian - tests || scratchCount >= MaxChunksPerGaussian)
                        return false;

                    scratch[scratchCount++] = new ChunkSpan
                    {
                        cx = cx,
                        cy = cy,
                        cz = cz,
                        minX = localMinX,
                        minY = localMinY,
                        minZ = localMinZ,
                        maxX = localMaxX,
                        maxY = localMaxY,
                        maxZ = localMaxZ,
                        tests = (int)tests
                    };
                    scratchTests += tests;
                }
            }
        }

        return scratchCount > 0 && scratchTests <= MaxVoxelsPerGaussian;
    }

    bool WriteStamps(int offset)
    {
        for (int i = 0; i < scratchCount; i++)
        {
            ChunkSpan span = scratch[i];
            long key = Pack(span.cx, span.cy, span.cz);
            if (!chunkLookup.TryGetValue(key, out int chunkIndex))
            {
                Fail("청크 인덱스를 찾지 못했습니다. 기존 결과를 유지합니다.");
                return false;
            }

            stamps[offset + i] = new GaussianStamp
            {
                position = new Vector4(emitMu.x, emitMu.y, emitMu.z, emitOpacity),
                axisA = new Vector4(emitAxisA.x, emitAxisA.y, emitAxisA.z, span.cx * ChunkSize),
                axisB = new Vector4(emitAxisB.x, emitAxisB.y, emitAxisB.z, span.cy * ChunkSize),
                axisC = new Vector4(emitAxisC.x, emitAxisC.y, emitAxisC.z, span.cz * ChunkSize),
                cellMin = new Int4 { x = span.minX, y = span.minY, z = span.minZ, w = chunkIndex * ChunkVolume },
                cellMax = new Int4 { x = span.maxX, y = span.maxY, z = span.maxZ, w = 0 }
            };
        }

        return true;
    }

    void BindOpacity(int stampCount)
    {
        shader.SetBuffer(opacityKernel, "_Gaussians", stampBuffer);
        shader.SetBuffer(opacityKernel, "_Occupancy", occupancyBuffer);
        shader.SetFloat("_VoxelSize", voxelSize);
        shader.SetFloat("_CutoffK2", CutoffSigma * CutoffSigma);
        shader.SetFloat("_ContributionScale", ContributionScale);
        shader.SetVector("_Origin", Vector4.zero);
        shader.SetInt("_ChunkSize", ChunkSize);
        shader.SetInt("_ClearCount", occupancyLength);
        shader.SetInt("_IndexOffset", 0);
        shader.SetInt("_GaussianCount", stampCount);
        shader.SetInt("_MaxVoxelsPerGaussian", MaxVoxelsPerGaussian);
    }

    bool DispatchChecked(int kernel, int groups)
    {
        if (closed)
            return false;
        if (kernel < 0 || groups < 1)
        {
            Fail("GPU 커널 인덱스가 유효하지 않습니다. 인덱스 " + kernel + ". 미리보기를 바꾸지 않습니다. 기존 결과를 유지합니다.");
            return false;
        }

        bool invalid = false;
        Application.LogCallback onLog = (condition, stack, type) =>
        {
            if (type == LogType.Error && condition.Contains("Kernel at index") && condition.Contains("invalid"))
                invalid = true;
        };
        Application.logMessageReceived += onLog;
        try
        {
            shader.Dispatch(kernel, groups, 1, 1);
        }
        finally
        {
            Application.logMessageReceived -= onLog;
        }

        if (!invalid)
            return true;

        Fail("GPU 커널 " + kernel + "이 유효하지 않아 생성을 중단했습니다. 미리보기를 바꾸지 않습니다. 기존 결과를 유지합니다.");
        return false;
    }

    public static bool RunSyntheticCheck(ComputeShader shader)
    {
        if (shader == null || !shader.HasKernel("CSOpacity"))
        {
            Debug.LogError("[VoxelCollision] 합성 검증을 하지 못했습니다. CSOpacity 커널이 없습니다. 기존 결과를 유지합니다.");
            return false;
        }

        const float size = 1f;
        const float cutoff = 9f;
        Vector3 mu = new Vector3(1.5f, 1.5f, 1.5f);
        Vector3 axisA = new Vector3(0.4f, 0f, 0f);
        Vector3 axisB = new Vector3(0f, 0.4f, 0f);
        Vector3 axisC = new Vector3(0f, 0f, 0.4f);
        float[] opacities = { 1f, 0.5f };
        int kernel = shader.FindKernel("CSOpacity");
        var stamps = new GaussianStamp[opacities.Length];
        for (int i = 0; i < opacities.Length; i++)
        {
            stamps[i] = new GaussianStamp
            {
                position = new Vector4(mu.x, mu.y, mu.z, opacities[i]),
                axisA = new Vector4(axisA.x, axisA.y, axisA.z, 0f),
                axisB = new Vector4(axisB.x, axisB.y, axisB.z, 0f),
                axisC = new Vector4(axisC.x, axisC.y, axisC.z, 0f),
                cellMin = new Int4 { x = 0, y = 0, z = 0, w = 0 },
                cellMax = new Int4 { x = 2, y = 2, z = 2, w = 0 }
            };
        }

        uint[] expected = new uint[ChunkVolume];
        for (int gaussian = 0; gaussian < opacities.Length; gaussian++)
        {
            for (int z = 0; z <= 2; z++)
            {
                for (int y = 0; y <= 2; y++)
                {
                    for (int x = 0; x <= 2; x++)
                    {
                        Vector3 center = (new Vector3(x, y, z) + Vector3.one * 0.5f) * size;
                        float distanceSqr = MahalanobisSqr(center, mu, axisA, axisB, axisC);
                        if (distanceSqr > cutoff)
                            continue;
                        float weight = opacities[gaussian] * Mathf.Exp(-0.5f * distanceSqr);
                        uint quantum = (uint)(weight * ContributionScale + 0.5f);
                        if (quantum == 0)
                            continue;
                        expected[x + ChunkSize * (y + ChunkSize * z)] += quantum;
                    }
                }
            }
        }

        ComputeBuffer occupancy = null;
        ComputeBuffer gaussians = null;
        try
        {
            occupancy = new ComputeBuffer(ChunkVolume, sizeof(uint));
            occupancy.SetData(new uint[ChunkVolume]);
            gaussians = new ComputeBuffer(stamps.Length, Marshal.SizeOf<GaussianStamp>());
            gaussians.SetData(stamps);
            shader.SetBuffer(kernel, "_Occupancy", occupancy);
            shader.SetBuffer(kernel, "_Gaussians", gaussians);
            shader.SetFloat("_VoxelSize", size);
            shader.SetFloat("_CutoffK2", cutoff);
            shader.SetFloat("_ContributionScale", ContributionScale);
            shader.SetVector("_Origin", Vector4.zero);
            shader.SetInt("_ChunkSize", ChunkSize);
            shader.SetInt("_ClearCount", ChunkVolume);
            shader.SetInt("_IndexOffset", 0);
            shader.SetInt("_GaussianCount", stamps.Length);
            shader.SetInt("_MaxVoxelsPerGaussian", MaxVoxelsPerGaussian);

            bool invalid = false;
            Application.LogCallback onLog = (condition, stack, type) =>
            {
                if (type == LogType.Error && condition.Contains("Kernel at index") && condition.Contains("invalid"))
                    invalid = true;
            };
            Application.logMessageReceived += onLog;
            try
            {
                shader.Dispatch(kernel, 1, 1, 1);
            }
            finally
            {
                Application.logMessageReceived -= onLog;
            }

            if (invalid || kernel < 0)
            {
                Debug.LogError("[VoxelCollision] 합성 검증에서 CSOpacity 커널 " + kernel + "이 유효하지 않습니다. 생성을 시작하지 않습니다. 기존 결과를 유지합니다.");
                return false;
            }

            uint[] actual = new uint[ChunkVolume];
            occupancy.GetData(actual);
            int mismatches = 0;
            uint maxDifference = 0;
            for (int i = 0; i < expected.Length; i++)
            {
                uint difference = actual[i] > expected[i] ? actual[i] - expected[i] : expected[i] - actual[i];
                bool unexpected = expected[i] == 0 && actual[i] != 0;
                if (unexpected || difference > 1)
                {
                    mismatches++;
                    if (difference > maxDifference)
                        maxDifference = difference;
                }
            }

            int center = 1 + ChunkSize * (1 + ChunkSize * 1);
            if (mismatches > 0)
            {
                Debug.LogError("[VoxelCollision] 합성 검증 불일치 " + mismatches + "칸, 최대 차이 " + maxDifference +
                    ". 중심 기대 " + expected[center] + ", GPU " + actual[center] +
                    ". 생성을 시작하지 않습니다. 기존 결과를 유지합니다.");
                return false;
            }

            Debug.Log("[VoxelCollision] 합성 검증 통과. 중심 기여도 합 " + actual[center] + ".");
            return true;
        }
        catch (Exception error)
        {
            Debug.LogError("[VoxelCollision] 합성 검증에 실패했습니다. 기존 결과를 유지합니다. " + error.Message);
            return false;
        }
        finally
        {
            if (occupancy != null)
                occupancy.Release();
            if (gaussians != null)
                gaussians.Release();
        }
    }

    static float MahalanobisSqr(Vector3 point, Vector3 mu, Vector3 axisA, Vector3 axisB, Vector3 axisC)
    {
        Vector3 delta = point - mu;
        float ta = Vector3.Dot(delta, axisA) / Vector3.Dot(axisA, axisA);
        float tb = Vector3.Dot(delta, axisB) / Vector3.Dot(axisB, axisB);
        float tc = Vector3.Dot(delta, axisC) / Vector3.Dot(axisC, axisC);
        return ta * ta + tb * tb + tc * tc;
    }

    void RequestFence()
    {
        sliceInFlight = true;
        phase = Phase.BatchFence;
        int id = ++requestId;
        activeRequest = id;
        try
        {
            AsyncGPUReadback.Request(occupancyBuffer, sizeof(uint), 0, request => OnFence(request, id));
        }
        catch (Exception error)
        {
            sliceInFlight = false;
            Fail("GPU 배치 확인을 시작하지 못했습니다. 기존 결과를 유지합니다. " + error.Message);
        }
    }

    void OnFence(AsyncGPUReadbackRequest request, int id)
    {
        if (closed || id != activeRequest)
            return;

        sliceInFlight = false;
        try
        {
            if (request.hasError)
            {
                Fail("GPU 배치를 확인하지 못했습니다. 기존 결과를 유지합니다.");
                return;
            }

            if (discard || target == null)
            {
                if (string.IsNullOrEmpty(pendingMessage))
                    pendingMessage = "복셀 계산을 취소했습니다. 기존 결과를 유지합니다.";
                FinishPending();
                return;
            }

            phase = fenceKind == FenceKind.AfterClear || emitCursor < positions.Length ? Phase.Emit : Phase.Readback;
            if (phase == Phase.Readback)
                BeginReadback();
        }
        catch (Exception error)
        {
            Fail("GPU 배치 이후 처리를 하지 못했습니다. 기존 결과를 유지합니다. " + error.Message);
        }
    }

    void RequestRead(int uintOffset)
    {
        int count = Mathf.Min(ReadbackUintsPerFrame, occupancyLength - uintOffset);
        if (count <= 0 || occupancyBuffer == null)
        {
            Fail("GPU 결과 구간이 비어 있습니다. 기존 결과를 유지합니다.");
            return;
        }

        sliceInFlight = true;
        int id = ++requestId;
        activeRequest = id;
        try
        {
            AsyncGPUReadback.Request(occupancyBuffer, count * sizeof(uint), uintOffset * sizeof(uint), request => OnRead(request, id, uintOffset, count));
        }
        catch (Exception error)
        {
            sliceInFlight = false;
            Fail("GPU 결과 읽기를 시작하지 못했습니다. 기존 결과를 유지합니다. " + error.Message);
        }
    }

    void OnRead(AsyncGPUReadbackRequest request, int id, int uintOffset, int uintCount)
    {
        if (closed || id != activeRequest)
            return;

        sliceInFlight = false;
        try
        {
            if (request.hasError)
            {
                Fail("GPU에서 점유 결과를 읽지 못했습니다. 기존 결과를 유지합니다.");
                return;
            }

            if (discard || target == null)
            {
                if (string.IsNullOrEmpty(pendingMessage))
                    pendingMessage = "복셀 계산을 취소했습니다. 기존 결과를 유지합니다.";
                FinishPending();
                return;
            }

            NativeArray<uint> data = request.GetData<uint>();
            if (data.Length < uintCount)
                throw new InvalidOperationException("읽은 점유 구간이 요청보다 짧습니다.");

            uint units = (uint)thresholdUnits;
            for (int i = 0; i < uintCount; i++)
            {
                if (data[i] < units)
                    continue;
                int voxel = uintOffset + i;
                int chunkIndex = voxel / ChunkVolume;
                int local = voxel - chunkIndex * ChunkVolume;
                chunkBits[chunkIndex * ChunkWords + (local >> 5)] |= 1u << (local & 31);
                occupiedCount++;
            }

            nextSliceOffset = uintOffset + uintCount;
            status = "GPU 결과를 읽습니다. 전체 " + occupancyLength + "칸 중 " + nextSliceOffset + "칸. 이번 배치 " + uintCount + "칸";
            if (nextSliceOffset >= occupancyLength)
            {
                ReleaseOccupancy();
                surfaceCursor = 0;
                faceCount = 0;
                phase = Phase.CountFaces;
            }
        }
        catch (Exception error)
        {
            Fail("점유 결과를 저장하지 못했습니다. 기존 결과를 유지합니다. " + error.Message);
        }
    }

    void CancelInternal()
    {
        if (closed)
            return;

        discard = true;
        if (string.IsNullOrEmpty(pendingMessage))
            pendingMessage = "복셀 계산을 취소했습니다. 기존 결과를 유지합니다.";
        if (!sliceInFlight)
            FinishPending();
    }

    void Fail(string message)
    {
        if (closed)
            return;

        pendingError = true;
        pendingMessage = message;
        discard = true;
        if (sliceInFlight)
            return;

        FinishPending();
    }

    void FinishPending()
    {
        if (closed)
            return;

        ReleaseBuffers();
        PublishPending();
        Close();
    }

    void PublishPending()
    {
        if (string.IsNullOrEmpty(pendingMessage))
            return;

        if (pendingError)
            Debug.LogError("[VoxelCollision] " + pendingMessage);
        else
            Debug.Log("[VoxelCollision] " + pendingMessage);
        pendingMessage = null;
    }

    void ReleaseStampBuffer()
    {
        if (stampBuffer == null)
            return;
        stampBuffer.Release();
        stampBuffer = null;
    }

    void ReleaseOccupancy()
    {
        if (occupancyBuffer == null)
            return;
        occupancyBuffer.Release();
        occupancyBuffer = null;
    }

    void ReleaseBuffers()
    {
        ReleaseStampBuffer();
        ReleaseOccupancy();
    }

    void Close()
    {
        if (closed)
            return;

        closed = true;
        EditorApplication.update -= tick;
        if (current == this)
            current = null;
        positions = null;
        axes = null;
        colors = null;
        chunkSet = null;
        chunkKeys = null;
        coords = null;
        chunkLookup = null;
        chunkBits = null;
        verts = null;
        tris = null;
        stamps = null;
        scratch = null;
        zeroBlock = null;
        SceneView.RepaintAll();
        InternalEditorUtility.RepaintAllViews();
    }

    static long Pack(int x, int y, int z)
    {
        long ux = (long)(x + PackBias) & PackMask;
        long uy = (long)(y + PackBias) & PackMask;
        long uz = (long)(z + PackBias) & PackMask;
        return ux | (uy << 21) | (uz << 42);
    }

    static void Unpack(long key, out int x, out int y, out int z)
    {
        x = (int)(key & PackMask) - PackBias;
        y = (int)((key >> 21) & PackMask) - PackBias;
        z = (int)((key >> 42) & PackMask) - PackBias;
    }

    static bool InPackRange(int value)
    {
        return value >= -PackBias && value < PackBias;
    }

    static int FloorDiv(int value, int divisor)
    {
        int quotient = value / divisor;
        int remainder = value % divisor;
        if (remainder != 0 && value < 0)
            quotient--;
        return quotient;
    }

    static Vector3 EllipsoidRadius(Vector3 axisA, Vector3 axisB, Vector3 axisC, float extentK)
    {
        float radiusX = extentK * Mathf.Sqrt(axisA.x * axisA.x + axisB.x * axisB.x + axisC.x * axisC.x);
        float radiusY = extentK * Mathf.Sqrt(axisA.y * axisA.y + axisB.y * axisB.y + axisC.y * axisC.y);
        float radiusZ = extentK * Mathf.Sqrt(axisA.z * axisA.z + axisB.z * axisB.z + axisC.z * axisC.z);
        return new Vector3(radiusX, radiusY, radiusZ);
    }

    bool TryAxes(int index, out Vector3 axisA, out Vector3 axisB, out Vector3 axisC)
    {
        int axisIndex = index * 3;
        if (axes == null || axes.Length < axisIndex + 3)
        {
            axisA = axisB = axisC = Vector3.zero;
            return false;
        }

        axisA = axes[axisIndex];
        axisB = axes[axisIndex + 1];
        axisC = axes[axisIndex + 2];
        return true;
    }

    static bool IsFinite(Vector3 value)
    {
        return !float.IsNaN(value.x) && !float.IsNaN(value.y) && !float.IsNaN(value.z)
            && !float.IsInfinity(value.x) && !float.IsInfinity(value.y) && !float.IsInfinity(value.z);
    }

    static string Megabytes(long bytes)
    {
        return (bytes / (1024f * 1024f)).ToString("F1");
    }
}
