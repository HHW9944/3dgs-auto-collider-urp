using System;
using System.Collections.Generic;
using System.IO;
using GsPhysicsToolkit.Physics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Rendering;
#if UNITY_6000_0_OR_NEWER
using SessionObjectId = UnityEngine.EntityId;
#else
using SessionObjectId = System.Int32;
#endif

public class VoxelColliderBuildSession
{
    const int MaxExposedFaces = 1200000;
    const int MaxQuadsPerPart = 16000;
    const int MaxParts = 8;
    const int ScanChunksPerFrame = 256;
    const int MergeCellsPerFrame = 20000;
    const long MaxMeshBytes = 48L * 1024L * 1024L;

    enum Phase
    {
        Filter,
        Dilate,
        Erode,
        Scan,
        Merge,
        Cook
    }

    sealed class StagedPart
    {
        public string Path;
        public Mesh Mesh;
        public GameObject Object;
    }

    static VoxelColliderBuildSession current;

    readonly GaussianPhysicsObject target;
    readonly EditorApplication.CallbackFunction tick;
    readonly uint[] sourceBits;
    readonly Vector3Int[] sourceCoords;
    readonly bool filterClusters;
    readonly bool closeGaps;
    uint[] bits;
    Vector3Int[] coords;
    Dictionary<long, int> lookup;
    int activeCount;
    VoxelChunkGrid post;
    int postRemoved;
    int postAdded;
    readonly float voxelSize;
    readonly string sizeNote;
    readonly string assetKey;
    readonly string folder;
    readonly string token;
    readonly string[] previousPaths;
    readonly bool sceneUnsaved;
    readonly int chunkWords;
    readonly float m00, m01, m02, m03;
    readonly float m10, m11, m12, m13;
    readonly float m20, m21, m22, m23;

    VoxelFaceField field;
    List<VoxelGreedyMesh.Quad> quads;
    List<StagedPart> staged;
    Phase phase;
    int scanCursor;
    int cookIndex;
    int plannedParts;
    float progress;
    string status = "충돌 메시를 준비합니다.";
    bool closed;
    bool ticking;
    bool failed;

    public static bool IsRunning => current != null && !current.closed;
    public static float Progress => current == null ? 0f : current.progress;
    public static string Status => current == null ? string.Empty : current.status;
    public static int PlannedVertices => current == null || current.quads == null ? 0 : current.quads.Count * 4;
    public static int PlannedTriangles => current == null || current.quads == null ? 0 : current.quads.Count * 2;
    public static int PlannedParts => current == null ? 0 : current.plannedParts;

    VoxelColliderBuildSession(GaussianPhysicsObject target, Matrix4x4 worldToLocal, string sizeNote)
    {
        this.target = target;
        this.sizeNote = sizeNote;
        tick = Tick;
        sourceBits = target.gaussianVoxelChunkBits;
        sourceCoords = target.gaussianVoxelChunkCoords;
        filterClusters = target.removeIsolatedVoxels;
        closeGaps = target.closeSmallGaps;
        if (!filterClusters && !closeGaps)
        {
            bits = sourceBits;
            coords = sourceCoords;
            activeCount = target.gaussianVoxelChunkCount;
            phase = Phase.Scan;
        }
        else
        {
            phase = filterClusters ? Phase.Filter : Phase.Dilate;
        }
        voxelSize = target.gaussianVoxelBakedSize;
        assetKey = target.voxelColliderAssetKey;
        previousPaths = target.voxelColliderAssetPaths == null
            ? Array.Empty<string>()
            : (string[])target.voxelColliderAssetPaths.Clone();
        sceneUnsaved = string.IsNullOrEmpty(target.gameObject.scene.path);
        folder = FolderFor(target);
        token = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        chunkWords = VoxelGreedyMesh.WordsForChunk(VoxelGreedyMesh.ChunkSize);
        lookup = new Dictionary<long, int>(target.gaussianVoxelChunkCount);
        m00 = worldToLocal.m00;
        m01 = worldToLocal.m01;
        m02 = worldToLocal.m02;
        m03 = worldToLocal.m03;
        m10 = worldToLocal.m10;
        m11 = worldToLocal.m11;
        m12 = worldToLocal.m12;
        m13 = worldToLocal.m13;
        m20 = worldToLocal.m20;
        m21 = worldToLocal.m21;
        m22 = worldToLocal.m22;
        m23 = worldToLocal.m23;
        field = new VoxelFaceField();
        quads = new List<VoxelGreedyMesh.Quad>();
        staged = new List<StagedPart>();
    }

    public static void Start(GaussianPhysicsObject target)
    {
        if (target != null && target.voxelColliderOutput != GaussianPhysicsObject.VoxelColliderOutput.Mesh)
        {
            VoxelBoxBuildSession.Start(target);
            return;
        }

        if (Application.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
        {
            Debug.LogWarning("[VoxelCollider] Play 모드에서는 복셀화와 충돌 메시 생성을 실행하지 않습니다. 저장된 MeshCollider를 유지합니다.");
            return;
        }

        if (IsRunning || VoxelCollisionSession.IsRunning || VoxelBoxBuildSession.IsRunning)
        {
            Debug.LogWarning("[VoxelCollider] 이미 작업이 진행 중입니다. 기존 Collider를 유지합니다.");
            return;
        }

        bool meshOk = VoxelGreedyMesh.RunChecks(out string meshReport);
        bool batchOk = VoxelBatchPolicy.RunChecks(out string batchReport);
        bool postOk = VoxelOccupancyPost.RunChecks(out string postReport);
        if (!meshOk || !batchOk || !postOk)
        {
            Debug.LogError("[VoxelCollider] 합성 검증에 실패해 생성을 시작하지 않습니다. 기존 Collider를 유지합니다.\n" +
                meshReport + batchReport + postReport);
            return;
        }

        if (!TryPrepareTarget(target, out Matrix4x4 worldToLocal, out string sizeNote, out string error))
        {
            Debug.LogError("[VoxelCollider] " + error);
            return;
        }

        VoxelColliderBuildSession session = new VoxelColliderBuildSession(target, worldToLocal, sizeNote);
        if (!session.PreparePost(out error))
        {
            Debug.LogError("[VoxelCollider] " + error);
            return;
        }

        if (session.phase == Phase.Scan && !session.BuildLookup(out error))
        {
            Debug.LogError("[VoxelCollider] " + error);
            return;
        }

        current = session;
        EditorApplication.update += session.tick;
    }

    public static void Cancel()
    {
        if (current == null || current.closed)
            return;
        current.Fail("충돌 메시 생성을 취소했습니다. 기존 Collider와 Asset을 유지합니다.");
    }

    public static void Clear(GaussianPhysicsObject target)
    {
        if (target == null)
            return;
        if (Application.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
        {
            Debug.LogWarning("[VoxelCollider] Play 모드에서는 Collider를 지우지 않습니다. 저장된 MeshCollider를 유지합니다.");
            return;
        }

        if (IsRunning)
        {
            Debug.LogWarning("[VoxelCollider] 생성 중에는 Collider를 지울 수 없습니다.");
            return;
        }

        int removed = RemoveParts(target, null);
        int deleted = DeleteOwned(target.voxelColliderAssetKey, target.voxelColliderAssetPaths, null);
        target.voxelColliderAssetPaths = Array.Empty<string>();
        target.voxelColliderVertices = 0;
        target.voxelColliderTriangles = 0;
        target.voxelColliderParts = 0;
        target.voxelPostRemoved = 0;
        target.voxelPostAdded = 0;
        EditorUtility.SetDirty(target);
        EditorSceneManager.MarkSceneDirty(target.gameObject.scene);
        Debug.Log("[VoxelCollider] Collider " + removed + "개와 메시 Asset " + deleted +
            "개를 제거했습니다. 다른 오브젝트의 Asset과 점유 복셀은 유지합니다.");
    }

    static bool TryPrepareTarget(GaussianPhysicsObject target, out Matrix4x4 worldToLocal, out string sizeNote, out string error)
    {
        worldToLocal = Matrix4x4.identity;
        sizeNote = string.Empty;
        error = string.Empty;
        if (target == null)
        {
            error = "대상이 없습니다. 기존 Collider를 유지합니다.";
            return false;
        }

        if (target.colliderMode != GaussianPhysicsObject.ColliderGenerationMode.VoxelCollision)
        {
            error = "Voxel Collision 모드가 아닙니다. 기존 Collider를 유지합니다.";
            return false;
        }

        target.EnsureHierarchy();
        if (target.generatedColliders == null)
        {
            error = "GeneratedColliders가 없습니다. 기존 Collider를 유지합니다.";
            return false;
        }

        if (target.generatedColliders.GetComponentInParent<Rigidbody>(true) != null)
        {
            error = "상위에 Rigidbody가 있어 비볼록 MeshCollider를 만들지 않습니다. Rigidbody는 추가하지 않았고 기존 Collider를 유지합니다.";
            return false;
        }

        Vector3Int[] coords = target.gaussianVoxelChunkCoords;
        uint[] bits = target.gaussianVoxelChunkBits;
        int chunkCount = target.gaussianVoxelChunkCount;
        int words = VoxelGreedyMesh.WordsForChunk(VoxelGreedyMesh.ChunkSize);
        if (coords == null || bits == null || chunkCount <= 0 || coords.Length < chunkCount || bits.Length < chunkCount * words)
        {
            error = "점유 복셀이 없습니다. Generate Voxels를 먼저 실행하세요. 기존 Collider를 유지합니다.";
            return false;
        }

        if (target.gaussianVoxelChunkSize != VoxelGreedyMesh.ChunkSize)
        {
            error = "청크 크기가 " + target.gaussianVoxelChunkSize + "입니다. 현재 점유 형식은 4³만 사용합니다. 기존 Collider를 유지합니다.";
            return false;
        }

        if (float.IsNaN(target.gaussianVoxelBakedSize) || float.IsInfinity(target.gaussianVoxelBakedSize) || target.gaussianVoxelBakedSize < 0.01f)
        {
            error = "점유 데이터에 Voxel Size가 없습니다. Generate Voxels를 다시 실행하세요. 값은 바꾸지 않았고 기존 Collider를 유지합니다.";
            return false;
        }

        Vector3 scale = target.generatedColliders.lossyScale;
        if (Mathf.Abs(scale.x) < 1e-6f || Mathf.Abs(scale.y) < 1e-6f || Mathf.Abs(scale.z) < 1e-6f)
        {
            error = "Collider 부모 스케일이 0에 가깝습니다. Transform은 바꾸지 않았고 기존 Collider를 유지합니다.";
            return false;
        }

        worldToLocal = target.generatedColliders.worldToLocalMatrix;
        if (!MatrixFinite(worldToLocal))
        {
            error = "Collider 좌표 변환이 유효하지 않습니다. Transform은 바꾸지 않았고 기존 Collider를 유지합니다.";
            return false;
        }

        if (Mathf.Abs(target.gaussianVoxelBakedSize - target.gaussianVoxelSize) > 0.0001f)
        {
            sizeNote = " Inspector Voxel Size " + target.gaussianVoxelSize.ToString("F4") +
                "와 다릅니다. 메시는 점유에 기록된 " + target.gaussianVoxelBakedSize.ToString("F4") +
                "을 사용합니다. Inspector 값은 바꾸지 않았습니다.";
        }

        if (string.IsNullOrEmpty(target.voxelColliderAssetKey))
            target.voxelColliderAssetKey = Guid.NewGuid().ToString("N");
        return true;
    }

    bool PreparePost(out string error)
    {
        error = string.Empty;
        if (!filterClusters && !closeGaps)
            return true;

        post = new VoxelChunkGrid(VoxelBatchPolicy.MaxChunks);
        int count = target.gaussianVoxelChunkCount;
        for (int i = 0; i < count; i++)
        {
            Vector3Int coord = sourceCoords[i];
            if (post.TryAddChunk(coord.x, coord.y, coord.z, sourceBits, i * chunkWords))
                continue;
            error = (string.IsNullOrEmpty(post.Error) ? "점유 후처리를 시작하지 못했습니다." : post.Error) + " 기존 Collider를 유지합니다.";
            return false;
        }

        return true;
    }

    void PostSlice()
    {
        if (phase == Phase.Filter)
        {
            if (!post.FilterStep(40000))
            {
                Fail((string.IsNullOrEmpty(post.Error) ? "고립 복셀 제거에 실패했습니다." : post.Error) + " 기존 Collider를 유지합니다.");
                return;
            }

            progress = 0.02f;
            status = "작은 고립 복셀을 제거합니다. 제거 " + post.Removed + "개. 최소 성분 " + VoxelChunkGrid.MinClusterVoxels + "복셀";
            if (!post.FilterDone)
                return;
            phase = closeGaps ? Phase.Dilate : Phase.Scan;
            if (phase == Phase.Scan)
                FinishPost();
            return;
        }

        if (phase == Phase.Dilate)
        {
            if (!post.DilateStep(8000))
            {
                Fail((string.IsNullOrEmpty(post.Error) ? "틈 메우기에 실패했습니다." : post.Error) + " 기존 Collider를 유지합니다.");
                return;
            }

            progress = 0.04f;
            status = "반경 1복셀로 팽창합니다. 청크 " + post.ChunkCount + "개";
            if (!post.DilateDone)
                return;
            phase = Phase.Erode;
            return;
        }

        if (!post.ErodeStep(8000))
        {
            Fail((string.IsNullOrEmpty(post.Error) ? "틈 메우기에 실패했습니다." : post.Error) + " 기존 Collider를 유지합니다.");
            return;
        }

        progress = 0.06f;
        status = "반경 1복셀로 침식합니다. 추가 " + post.Added + "개, 제거 " + post.Removed + "개";
        if (!post.ErodeDone)
            return;
        FinishPost();
    }

    void FinishPost()
    {
        int count = post.ChunkCount;
        if (count <= 0)
        {
            Fail("후처리 후 청크가 없습니다. 기존 Collider를 유지합니다.");
            return;
        }

        int[] xs = new int[count];
        int[] ys = new int[count];
        int[] zs = new int[count];
        uint[] dest = new uint[count * chunkWords];
        post.Write(xs, ys, zs, dest, chunkWords);
        coords = new Vector3Int[count];
        for (int i = 0; i < count; i++)
            coords[i] = new Vector3Int(xs[i], ys[i], zs[i]);
        bits = dest;
        activeCount = count;
        postRemoved = post.Removed;
        postAdded = post.Added;
        lookup.Clear();
        if (!BuildLookup(out string error))
        {
            Fail(error);
            return;
        }

        post = null;
        phase = Phase.Scan;
    }

    bool BuildLookup(out string error)
    {
        error = string.Empty;
        int count = activeCount;
        for (int i = 0; i < count; i++)
        {
            Vector3Int coord = coords[i];
            if (!VoxelGreedyMesh.InPackRange(coord.x) || !VoxelGreedyMesh.InPackRange(coord.y) || !VoxelGreedyMesh.InPackRange(coord.z))
            {
                error = "청크 좌표가 범위를 벗어납니다. 기존 Collider를 유지합니다.";
                return false;
            }

            long key = VoxelGreedyMesh.PackChunk(coord.x, coord.y, coord.z);
            if (lookup.ContainsKey(key))
            {
                error = "같은 청크가 두 번 있습니다. 기존 Collider를 유지합니다.";
                return false;
            }

            lookup.Add(key, i);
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
                Fail("대상이 없어 생성을 중단했습니다. 기존 Collider를 유지합니다.");
                return;
            }

            if (target.gaussianVoxelChunkBits != sourceBits || target.gaussianVoxelChunkCoords != sourceCoords)
            {
                Fail("점유 데이터가 바뀌어 생성을 중단했습니다. 기존 Collider를 유지합니다.");
                return;
            }

            if (phase == Phase.Filter || phase == Phase.Dilate || phase == Phase.Erode)
                PostSlice();
            else if (phase == Phase.Scan)
                ScanSlice();
            else if (phase == Phase.Merge)
                MergeSlice();
            else
                CookSlice();
        }
        catch (Exception error)
        {
            Fail("충돌 메시 생성 중 예외가 발생했습니다. 기존 Collider를 유지합니다. " + error.Message);
        }
        finally
        {
            ticking = false;
            if (!closed)
            {
                SceneView.RepaintAll();
                InternalEditorUtility.RepaintAllViews();
            }
        }
    }

    void ScanSlice()
    {
        int count = activeCount;
        int end = Mathf.Min(count, scanCursor + ScanChunksPerFrame);
        for (int i = scanCursor; i < end; i++)
        {
            Vector3Int coord = coords[i];
            int result = VoxelGreedyMesh.CollectChunk(
                coord.x,
                coord.y,
                coord.z,
                bits,
                i * chunkWords,
                VoxelGreedyMesh.ChunkSize,
                Occupied,
                field,
                MaxExposedFaces);
            if (result < 0)
            {
                Fail(result == -2
                    ? "노출면이 상한 " + MaxExposedFaces + "개를 넘습니다. 기존 Collider를 유지합니다."
                    : "점유 청크를 읽지 못했습니다. 기존 Collider를 유지합니다.");
                return;
            }
        }

        scanCursor = end;
        progress = 0.05f + 0.3f * scanCursor / Mathf.Max(count, 1);
        status = "노출면을 모읍니다. 청크 " + count + "개 중 " + scanCursor + "개. 노출면 " + field.Exposed + "개";
        if (scanCursor < count)
            return;

        field.BeginMerge();
        phase = Phase.Merge;
    }

    void MergeSlice()
    {
        if (!field.MergeStep(MergeCellsPerFrame, quads))
        {
            Fail("노출면 병합에 실패했습니다. 기존 Collider를 유지합니다.");
            return;
        }

        progress = 0.35f + 0.35f * field.Consumed / Mathf.Max(field.Exposed, 1);
        status = "같은 평면의 노출면을 합칩니다. 노출면 " + field.Exposed + "개 중 " + field.Consumed +
            "개. 병합 사각형 " + quads.Count + "개";
        if (!field.MergeFinished)
            return;

        if (field.Consumed != field.Exposed || field.Area != field.Exposed)
        {
            Fail("병합 면적 " + field.Area + "과 노출면 " + field.Exposed + "이 다릅니다. 기존 Collider를 유지합니다.");
            return;
        }

        if (quads.Count == 0)
        {
            Fail("노출면이 없습니다. 기존 Collider를 유지합니다.");
            return;
        }

        plannedParts = Mathf.CeilToInt(quads.Count / (float)MaxQuadsPerPart);
        long bytes = (long)quads.Count * (4L * 12L + 6L * 4L);
        if (plannedParts > MaxParts || bytes > MaxMeshBytes)
        {
            Fail("충돌 메시가 상한을 넘습니다. 정점 " + (quads.Count * 4) +
                ", 삼각형 " + (quads.Count * 2) +
                ", 예상 " + (bytes / (1024f * 1024f)).ToString("F1") + "MB" +
                ", 분할 " + plannedParts +
                ". 상한은 분할 " + MaxParts + "개, " + (MaxMeshBytes / (1024 * 1024)) +
                "MB입니다. 기존 Collider를 유지합니다.");
            return;
        }

        phase = Phase.Cook;
        status = "충돌 메시를 저장합니다. 정점 " + (quads.Count * 4) +
            ", 삼각형 " + (quads.Count * 2) +
            ", 예상 " + (bytes / (1024f * 1024f)).ToString("F1") + "MB, 분할 " + plannedParts + "개";
    }

    void CookSlice()
    {
        if (!MatrixMatches())
        {
            Fail("생성 중 Transform이 바뀌었습니다. Transform은 되돌리지 않았고 기존 Collider를 유지합니다.");
            return;
        }

        if (!EnsureAssetFolder())
            return;

        int start = cookIndex * MaxQuadsPerPart;
        int count = Mathf.Min(MaxQuadsPerPart, quads.Count - start);
        string path = folder + "/VoxelCollider_" + cookIndex + "_" + token + ".asset";
        if (!IsNewStagingPath(path) || AssetDatabase.LoadAssetAtPath<Mesh>(path) != null)
        {
            Fail("새 메시 경로를 만들지 못했습니다. 기존 Asset은 유지합니다. " + path);
            return;
        }

        Vector3[] vertices = new Vector3[count * 4];
        int[] triangles = new int[count * 6];
        for (int i = 0; i < count; i++)
        {
            VoxelGreedyMesh.Quad quad = quads[start + i];
            int vertex = i * 4;
            for (int corner = 0; corner < 4; corner++)
            {
                VoxelGreedyMesh.Corner(quad, corner, out int x, out int y, out int z);
                VoxelGreedyMesh.MultiplyAffine(
                    m00, m01, m02, m03,
                    m10, m11, m12, m13,
                    m20, m21, m22, m23,
                    x * voxelSize, y * voxelSize, z * voxelSize,
                    out float lx, out float ly, out float lz);
                if (float.IsNaN(lx) || float.IsInfinity(lx) || float.IsNaN(ly) || float.IsInfinity(ly) || float.IsNaN(lz) || float.IsInfinity(lz))
                {
                    Fail("충돌 메시 좌표가 유효하지 않습니다. 기존 Collider를 유지합니다.");
                    return;
                }

                vertices[vertex + corner] = new Vector3(lx, ly, lz);
            }

            int triangle = i * 6;
            triangles[triangle] = vertex;
            triangles[triangle + 1] = vertex + 1;
            triangles[triangle + 2] = vertex + 2;
            triangles[triangle + 3] = vertex;
            triangles[triangle + 4] = vertex + 2;
            triangles[triangle + 5] = vertex + 3;
        }

        Mesh mesh = new Mesh { name = "VoxelCollider_" + cookIndex };
        mesh.indexFormat = vertices.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh.SetVertices(vertices);
        mesh.SetTriangles(triangles, 0);
        mesh.RecalculateBounds();
        AssetDatabase.CreateAsset(mesh, path);
        StagedPart part = new StagedPart { Path = path, Mesh = mesh };
        staged.Add(part);

        GameObject colliderObject = new GameObject("VoxelCollisionMesh_" + cookIndex);
        part.Object = colliderObject;
        colliderObject.transform.SetParent(target.generatedColliders, false);
        colliderObject.transform.localPosition = Vector3.zero;
        colliderObject.transform.localRotation = Quaternion.identity;
        colliderObject.transform.localScale = Vector3.one;
        colliderObject.isStatic = false;
        VoxelColliderPart marker = colliderObject.AddComponent<VoxelColliderPart>();
        marker.meshAssetPath = path;
        MeshCollider meshCollider = colliderObject.AddComponent<MeshCollider>();
        meshCollider.convex = false;
        meshCollider.isTrigger = false;
        meshCollider.cookingOptions = MeshColliderCookingOptions.CookForFasterSimulation
            | MeshColliderCookingOptions.EnableMeshCleaning
            | MeshColliderCookingOptions.WeldColocatedVertices
            | MeshColliderCookingOptions.UseFastMidphase;
        meshCollider.sharedMesh = mesh;
        meshCollider.convex = false;
        meshCollider.isTrigger = false;
        if (meshCollider.sharedMesh != mesh || meshCollider.convex || meshCollider.isTrigger || colliderObject.GetComponent<Rigidbody>() != null)
        {
            Fail("MeshCollider를 만들지 못했습니다. 기존 Collider를 유지합니다.");
            return;
        }

        cookIndex++;
        progress = 0.7f + 0.25f * cookIndex / Mathf.Max(plannedParts, 1);
        status = "MeshCollider를 만듭니다. 분할 " + plannedParts + "개 중 " + cookIndex + "개. 이번 사각형 " + count + "개";
        if (cookIndex < plannedParts)
            return;
        Commit();
    }

    void Commit()
    {
        if (!MatrixMatches())
        {
            Fail("저장 전에 Transform이 바뀌었습니다. 새 메시는 버리고 기존 Collider를 유지합니다.");
            return;
        }

        for (int i = 0; i < staged.Count; i++)
        {
            StagedPart part = staged[i];
            MeshCollider meshCollider = part.Object != null ? part.Object.GetComponent<MeshCollider>() : null;
            if (part.Object == null || meshCollider == null || meshCollider.sharedMesh == null || meshCollider.convex || meshCollider.isTrigger)
            {
                Fail("저장 전 검증에 실패했습니다. 기존 Collider를 유지합니다.");
                return;
            }
        }

        HashSet<SessionObjectId> keep = new HashSet<SessionObjectId>();
        string[] paths = new string[staged.Count];
        for (int i = 0; i < staged.Count; i++)
        {
            keep.Add(SessionId(staged[i].Object));
            paths[i] = staged[i].Path;
            EditorUtility.SetDirty(staged[i].Mesh);
        }

        RemoveParts(target, keep);
        DeleteOwned(assetKey, previousPaths, paths);
        target.voxelColliderAssetKey = assetKey;
        target.voxelColliderAssetPaths = paths;
        target.voxelColliderVertices = quads.Count * 4;
        target.voxelColliderTriangles = quads.Count * 2;
        target.voxelColliderParts = staged.Count;
        target.voxelPostRemoved = postRemoved;
        target.voxelPostAdded = postAdded;
        VoxelBoxBuildSession.SuspendActiveBoxes(target);
        target.voxelColliderActiveOutput = GaussianPhysicsObject.VoxelColliderOutput.Mesh;
        target.voxelColliderHasActiveOutput = true;
        EditorUtility.SetDirty(target);
        EditorSceneManager.MarkSceneDirty(target.gameObject.scene);
        AssetDatabase.SaveAssets();
        string sceneNote = sceneUnsaved
            ? " 씬이 아직 저장되지 않았습니다. 메시 Asset은 저장됐으니 씬을 저장해야 재실행 후에도 Collider가 남습니다."
            : " 씬을 저장하면 재실행과 Play 모드 이후에도 이 MeshCollider가 남습니다.";
        Debug.Log("[VoxelCollider] 충돌 메시를 저장했습니다. 사각형 " + quads.Count +
            ", 정점 " + target.voxelColliderVertices +
            ", 삼각형 " + target.voxelColliderTriangles +
            ", 분할 " + target.voxelColliderParts +
            ", VoxelSize " + voxelSize.ToString("F4") +
            ", 경로 " + folder +
            "." + sizeNote + sceneNote +
            " 후처리 제거 " + postRemoved + "개, 추가 " + postAdded +
            "개. 원본 점유는 유지했습니다. 루트 Transform은 바꾸지 않았습니다. Convex와 Is Trigger는 꺼져 있고 Rigidbody는 없습니다.");
        Close();
    }

    bool EnsureAssetFolder()
    {
        try
        {
            EnsureFolder(folder);
            return true;
        }
        catch (Exception error)
        {
            Fail("메시 폴더를 만들지 못했습니다. 기존 Collider를 유지합니다. " + error.Message);
            return false;
        }
    }

    bool Occupied(int x, int y, int z)
    {
        int chunkX = VoxelGreedyMesh.FloorDiv(x, VoxelGreedyMesh.ChunkSize);
        int chunkY = VoxelGreedyMesh.FloorDiv(y, VoxelGreedyMesh.ChunkSize);
        int chunkZ = VoxelGreedyMesh.FloorDiv(z, VoxelGreedyMesh.ChunkSize);
        if (!VoxelGreedyMesh.InPackRange(chunkX) || !VoxelGreedyMesh.InPackRange(chunkY) || !VoxelGreedyMesh.InPackRange(chunkZ))
            return false;
        if (!lookup.TryGetValue(VoxelGreedyMesh.PackChunk(chunkX, chunkY, chunkZ), out int chunkIndex))
            return false;
        int localX = x - chunkX * VoxelGreedyMesh.ChunkSize;
        int localY = y - chunkY * VoxelGreedyMesh.ChunkSize;
        int localZ = z - chunkZ * VoxelGreedyMesh.ChunkSize;
        int local = localX + VoxelGreedyMesh.ChunkSize * (localY + VoxelGreedyMesh.ChunkSize * localZ);
        return VoxelGreedyMesh.ReadOccupied(bits, chunkIndex * chunkWords, local);
    }

    bool MatrixMatches()
    {
        if (target == null || target.generatedColliders == null)
            return false;
        Matrix4x4 currentMatrix = target.generatedColliders.worldToLocalMatrix;
        return Nearly(currentMatrix.m00, m00) && Nearly(currentMatrix.m01, m01) && Nearly(currentMatrix.m02, m02) && Nearly(currentMatrix.m03, m03)
            && Nearly(currentMatrix.m10, m10) && Nearly(currentMatrix.m11, m11) && Nearly(currentMatrix.m12, m12) && Nearly(currentMatrix.m13, m13)
            && Nearly(currentMatrix.m20, m20) && Nearly(currentMatrix.m21, m21) && Nearly(currentMatrix.m22, m22) && Nearly(currentMatrix.m23, m23);
    }

    bool IsNewStagingPath(string path)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(assetKey))
            return false;
        string normalized = path.Replace('\\', '/');
        if (!normalized.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
            return false;
        if (normalized.IndexOf("/" + assetKey + "/", StringComparison.OrdinalIgnoreCase) < 0)
            return false;
        if (!Path.GetFileName(normalized).StartsWith("VoxelCollider_", StringComparison.Ordinal))
            return false;
        for (int i = 0; i < previousPaths.Length; i++)
        {
            if (string.IsNullOrEmpty(previousPaths[i]))
                continue;
            if (string.Equals(previousPaths[i].Replace('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    void Fail(string message)
    {
        if (failed || closed)
            return;
        failed = true;
        DiscardStaged();
        Debug.LogError("[VoxelCollider] " + message);
        Close();
    }

    void DiscardStaged()
    {
        for (int i = staged.Count - 1; i >= 0; i--)
        {
            StagedPart part = staged[i];
            if (part.Object != null)
                UnityEngine.Object.DestroyImmediate(part.Object);
            if (IsNewStagingPath(part.Path) && AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(part.Path) != null)
                AssetDatabase.DeleteAsset(part.Path);
            else if (part.Mesh != null)
                UnityEngine.Object.DestroyImmediate(part.Mesh);
        }

        staged.Clear();
    }

    void Close()
    {
        if (closed)
            return;
        closed = true;
        EditorApplication.update -= tick;
        if (current == this)
            current = null;
        field = null;
        quads = null;
        staged = null;
        SceneView.RepaintAll();
        InternalEditorUtility.RepaintAllViews();
    }

    static int RemoveParts(GaussianPhysicsObject target, HashSet<SessionObjectId> keep)
    {
        if (target.generatedColliders == null)
            return 0;
        VoxelColliderPart[] parts = target.generatedColliders.GetComponentsInChildren<VoxelColliderPart>(true);
        int removed = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] == null)
                continue;
            if (keep != null && keep.Contains(SessionId(parts[i].gameObject)))
                continue;
            UnityEngine.Object.DestroyImmediate(parts[i].gameObject);
            removed++;
        }

        return removed;
    }

    static int DeleteOwned(string key, string[] recorded, string[] keepPaths)
    {
        if (recorded == null)
            return 0;
        int deleted = 0;
        for (int i = 0; i < recorded.Length; i++)
        {
            string path = recorded[i] == null ? string.Empty : recorded[i].Replace('\\', '/');
            if (keepPaths != null)
            {
                bool keep = false;
                for (int k = 0; k < keepPaths.Length; k++)
                {
                    if (string.Equals(path, keepPaths[k], StringComparison.OrdinalIgnoreCase))
                    {
                        keep = true;
                        break;
                    }
                }

                if (keep)
                    continue;
            }

            if (!VoxelGreedyMesh.IsOwnedMeshPath(path, key, recorded))
            {
                if (!string.IsNullOrEmpty(path))
                    Debug.LogWarning("[VoxelCollider] 소유가 확인되지 않은 메시는 삭제하지 않습니다. " + path);
                continue;
            }

            if (AssetDatabase.LoadAssetAtPath<Mesh>(path) == null)
                continue;
            if (AssetDatabase.DeleteAsset(path))
                deleted++;
        }

        return deleted;
    }

    static string FolderFor(GaussianPhysicsObject target)
    {
        string scenePath = target.gameObject.scene.path;
        string root;
        if (string.IsNullOrEmpty(scenePath))
        {
            root = "Assets/VoxelColliders";
        }
        else
        {
            string directory = Path.GetDirectoryName(scenePath).Replace('\\', '/');
            string sceneName = Path.GetFileNameWithoutExtension(scenePath);
            root = directory + "/" + sceneName + "_VoxelColliders";
        }

        return root + "/" + target.voxelColliderAssetKey;
    }

    static void EnsureFolder(string folder)
    {
        folder = folder.Replace('\\', '/');
        if (AssetDatabase.IsValidFolder(folder))
            return;
        string parent = Path.GetDirectoryName(folder).Replace('\\', '/');
        if (!AssetDatabase.IsValidFolder(parent))
            EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, Path.GetFileName(folder));
    }

    static bool MatrixFinite(Matrix4x4 matrix)
    {
        return Finite(matrix.m00) && Finite(matrix.m01) && Finite(matrix.m02) && Finite(matrix.m03)
            && Finite(matrix.m10) && Finite(matrix.m11) && Finite(matrix.m12) && Finite(matrix.m13)
            && Finite(matrix.m20) && Finite(matrix.m21) && Finite(matrix.m22) && Finite(matrix.m23);
    }

    static bool Finite(float value)
    {
        return !float.IsNaN(value) && !float.IsInfinity(value);
    }

    static bool Nearly(float a, float b)
    {
        return Mathf.Abs(a - b) <= 0.000001f;
    }

    static SessionObjectId SessionId(UnityEngine.Object target)
    {
#if UNITY_6000_0_OR_NEWER
        return target.GetEntityId();
#else
        return target.GetInstanceID();
#endif
    }
}
