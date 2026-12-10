using System;
using System.Collections.Generic;
using System.Diagnostics;
using Debug = UnityEngine.Debug;
using GsPhysicsToolkit.Physics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;

public class VoxelBoxBuildSession
{
    const int SpawnPerFrame = 128;
    const double FrameMilliseconds = 8.0;
    const string StagingName = "VoxelBoxStaging";

    enum Phase
    {
        Filter,
        Dilate,
        Erode,
        Plan,
        Confirm,
        Spawn,
        Publish,
        Quiesce,
        Activate,
        Retire
    }

    static VoxelBoxBuildSession current;

    readonly GaussianPhysicsObject target;
    readonly EditorApplication.CallbackFunction tick;
    readonly uint[] sourceBits;
    readonly Vector3Int[] sourceCoords;
    readonly bool filterClusters;
    readonly bool closeGaps;
    readonly bool individual;
    readonly int maxBoxes;
    readonly float voxelSize;
    readonly string sizeNote;
    readonly string generationId;
    readonly int chunkWords;
    readonly float m00, m01, m02, m03;
    readonly float m10, m11, m12, m13;
    readonly float m20, m21, m22, m23;

    uint[] bits;
    Vector3Int[] coords;
    int activeCount;
    VoxelChunkGrid post;
    int postRemoved;
    int postAdded;
    VoxelBoxPlan plan;
    readonly List<VoxelBoxPart> created = new List<VoxelBoxPart>();
    readonly List<MeshSuspend> suspendedMeshes = new List<MeshSuspend>();
    readonly List<BoxCollider> disabledBoxes = new List<BoxCollider>();
    readonly List<VoxelBoxPart> previousParts = new List<VoxelBoxPart>();
    GameObject staging;
    Phase phase;
    int spawnIndex;
    int publishIndex;
    int childCursor;
    int quiesceIndex;
    int activateIndex;
    int retireIndex;
    int cleanIndex;
    float progress;
    string status = "BoxCollider 생성을 준비합니다.";
    bool closed;
    bool ticking;
    bool failed;
    bool asked;
    bool meshesSuspended;
    bool previousCollected;

    public static bool IsRunning => current != null && !current.closed;
    public static float Progress => current == null ? 0f : current.progress;
    public static string Status => current == null ? string.Empty : current.status;
    public static int Occupied => current == null || current.plan == null ? 0 : current.plan.Occupied;
    public static int Planned => current == null || current.plan == null ? 0 : current.plan.Planned;
    public static int Created => current == null ? 0 : current.spawnIndex;

    static VoxelBoxBuildSession()
    {
        AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
    }

    static void OnBeforeAssemblyReload()
    {
        if (current == null || current.closed)
            return;
        current.RestoreSuspended();
        current.DiscardAttempt();
        current.closed = true;
        EditorApplication.update -= current.tick;
        current = null;
    }

    VoxelBoxBuildSession(GaussianPhysicsObject target, Matrix4x4 worldToLocal, string sizeNote)
    {
        this.target = target;
        this.sizeNote = sizeNote;
        tick = Tick;
        sourceBits = target.gaussianVoxelChunkBits;
        sourceCoords = target.gaussianVoxelChunkCoords;
        filterClusters = target.removeIsolatedVoxels;
        closeGaps = target.closeSmallGaps;
        individual = target.voxelColliderOutput == GaussianPhysicsObject.VoxelColliderOutput.IndividualBoxes;
        int requested = target.voxelBoxMaxCount;
        maxBoxes = requested >= 1 ? requested : VoxelBoxMerge.DefaultMaxBoxes;
        voxelSize = target.gaussianVoxelBakedSize;
        generationId = Guid.NewGuid().ToString("N");
        chunkWords = VoxelGreedyMesh.WordsForChunk(VoxelGreedyMesh.ChunkSize);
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
        if (!filterClusters && !closeGaps)
        {
            bits = sourceBits;
            coords = sourceCoords;
            activeCount = target.gaussianVoxelChunkCount;
            phase = Phase.Plan;
        }
        else
        {
            phase = filterClusters ? Phase.Filter : Phase.Dilate;
        }
    }

    public static void Start(GaussianPhysicsObject target)
    {
        if (Application.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
        {
            Debug.LogWarning("[VoxelBox] Play 모드에서는 BoxCollider를 만들지 않습니다. 기존 Collider와 Mesh Asset은 유지합니다.");
            return;
        }

        if (target == null || target.voxelColliderOutput == GaussianPhysicsObject.VoxelColliderOutput.Mesh)
        {
            Debug.LogWarning("[VoxelBox] MeshCollider 출력은 기존 생성 경로를 사용합니다. 기존 Collider는 유지합니다.");
            return;
        }

        if (IsRunning || VoxelColliderBuildSession.IsRunning || VoxelCollisionSession.IsRunning)
        {
            Debug.LogWarning("[VoxelBox] 이미 작업이 진행 중입니다. 기존 Collider를 유지합니다.");
            return;
        }

        bool meshOk = VoxelGreedyMesh.RunChecks(out string meshReport);
        bool batchOk = VoxelBatchPolicy.RunChecks(out string batchReport);
        bool postOk = VoxelOccupancyPost.RunChecks(out string postReport);
        bool boxOk = VoxelBoxMerge.RunChecks(out string boxReport);
        if (!meshOk || !batchOk || !postOk || !boxOk)
        {
            Debug.LogError("[VoxelBox] 합성 검증에 실패해 생성을 시작하지 않습니다. 기존 Collider와 Mesh Asset은 유지합니다.\n"
                + meshReport + batchReport + postReport + boxReport);
            return;
        }

        if (!TryPrepareTarget(target, out Matrix4x4 worldToLocal, out string sizeNote, out string error))
        {
            Debug.LogError("[VoxelBox] " + error);
            return;
        }

        VoxelBoxBuildSession session = new VoxelBoxBuildSession(target, worldToLocal, sizeNote);
        if (!session.PreparePost(out error))
        {
            Debug.LogError("[VoxelBox] " + error);
            return;
        }

        if (session.phase == Phase.Plan && !session.BeginPlan(out error))
        {
            Debug.LogError("[VoxelBox] " + error);
            return;
        }

        Transform leftover = target.generatedColliders.Find(StagingName);
        if (leftover != null)
            UnityEngine.Object.DestroyImmediate(leftover.gameObject);

        current = session;
        EditorApplication.update += session.tick;
    }

    public static void Cancel()
    {
        if (current == null || current.closed || current.failed)
            return;
        if (current.phase == Phase.Retire)
        {
            Debug.LogWarning("[VoxelBox] 새 Collider는 이미 켜졌습니다. 확인된 이전 BoxCollider 정리만 끝까지 진행하고 Mesh Asset은 유지합니다.");
            return;
        }

        current.Fail("BoxCollider 생성을 취소했습니다. 이번 임시 객체만 정리하고 기존 Collider와 Mesh Asset은 유지합니다.");
    }

    public static void SuspendActiveBoxes(GaussianPhysicsObject target)
    {
        if (target == null || target.generatedColliders == null)
            return;
        VoxelBoxPart[] parts = target.generatedColliders.GetComponentsInChildren<VoxelBoxPart>(true);
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] != null && parts[i].gameObject.activeSelf)
                parts[i].gameObject.SetActive(false);
        }
    }

    public static void ClearBoxes(GaussianPhysicsObject target)
    {
        if (target == null || target.generatedColliders == null || IsRunning)
            return;
        VoxelBoxPart[] parts = target.generatedColliders.GetComponentsInChildren<VoxelBoxPart>(true);
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            if (parts[i] != null)
                UnityEngine.Object.DestroyImmediate(parts[i].gameObject);
        }

        Transform staging = target.generatedColliders.Find(StagingName);
        if (staging != null)
            UnityEngine.Object.DestroyImmediate(staging.gameObject);
        target.voxelBoxOccupied = 0;
        target.voxelBoxPlanned = 0;
        target.voxelBoxCreated = 0;
        target.voxelBoxGenerationId = string.Empty;
        if (target.generatedColliders.GetComponentInChildren<VoxelColliderPart>(true) == null)
            target.voxelColliderHasActiveOutput = false;
        else
        {
            target.voxelColliderActiveOutput = GaussianPhysicsObject.VoxelColliderOutput.Mesh;
            target.voxelColliderHasActiveOutput = true;
        }

        EditorUtility.SetDirty(target);
        EditorSceneManager.MarkSceneDirty(target.gameObject.scene);
    }

    public static int ActiveBoxCount(GaussianPhysicsObject target)
    {
        return CountBoxes(target, true);
    }

    public static int InactiveBoxCount(GaussianPhysicsObject target)
    {
        if (target == null || target.generatedColliders == null)
            return 0;
        VoxelBoxPart[] parts = target.generatedColliders.GetComponentsInChildren<VoxelBoxPart>(true);
        int count = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] != null && !parts[i].gameObject.activeInHierarchy && !IsStaging(parts[i]))
                count++;
        }

        return count;
    }

    public static int ActiveMeshCount(GaussianPhysicsObject target)
    {
        return CountMeshes(target, true);
    }

    public static int InactiveMeshCount(GaussianPhysicsObject target)
    {
        return CountMeshes(target, false);
    }

    public static bool HasExistingResults(GaussianPhysicsObject target)
    {
        if (target == null || target.generatedColliders == null)
            return false;
        if (target.generatedColliders.GetComponentInChildren<VoxelColliderPart>(true) != null)
            return true;
        VoxelBoxPart[] parts = target.generatedColliders.GetComponentsInChildren<VoxelBoxPart>(true);
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] != null && !IsStaging(parts[i]))
                return true;
        }

        return false;
    }

    public static bool HasManualEdits(GaussianPhysicsObject target)
    {
        return HasManualEdits(target, out _);
    }

    public static bool HasManualEdits(GaussianPhysicsObject target, out string summary)
    {
        summary = string.Empty;
        if (IsRunning)
            return false;
        return CollectEdits(target, null, out summary);
    }

    static bool CollectEdits(GaussianPhysicsObject target, string ignoreGeneration, out string summary)
    {
        summary = string.Empty;
        if (target == null || target.generatedColliders == null)
            return false;
        VoxelBoxPart[] parts = target.generatedColliders.GetComponentsInChildren<VoxelBoxPart>(true);
        int matched = 0;
        int foreign = 0;
        int changed = 0;
        string id = target.voxelBoxGenerationId ?? string.Empty;
        for (int i = 0; i < parts.Length; i++)
        {
            VoxelBoxPart part = parts[i];
            if (part == null || IsStaging(part))
                continue;
            if (!string.IsNullOrEmpty(ignoreGeneration) && part.generationId == ignoreGeneration)
                continue;
            if (string.IsNullOrEmpty(id) || part.generationId != id)
            {
                foreign++;
                continue;
            }

            matched++;
            if (Differs(part))
                changed++;
        }

        if (!VoxelBoxMerge.CensusDiffers(target.voxelBoxCreated, matched, foreign, changed))
            return false;
        int missing = Math.Max(0, target.voxelBoxCreated - matched);
        summary = "수정 또는 비활성화 " + changed + "개, 삭제 " + missing + "개, 다른 생성본 " + foreign + "개";
        return true;
    }

    static bool TryPrepareTarget(GaussianPhysicsObject target, out Matrix4x4 worldToLocal, out string sizeNote, out string error)
    {
        worldToLocal = Matrix4x4.identity;
        sizeNote = string.Empty;
        error = string.Empty;
        if (target.colliderMode != GaussianPhysicsObject.ColliderGenerationMode.VoxelCollision)
        {
            error = "Voxel Collision 모드가 아닙니다. 기존 Collider는 유지됩니다.";
            return false;
        }

        target.EnsureHierarchy();
        if (target.generatedColliders == null)
        {
            error = "GeneratedColliders가 없습니다. 기존 Collider는 유지합니다.";
            return false;
        }

        if (!GaussianWorldPose.IsUniformSimilarity(target.generatedColliders.localToWorldMatrix, out string poseReason))
        {
            error = poseReason + " Voxel Size는 바꾸지 않았고 기존 Collider는 유지됩니다.";
            return false;
        }

        Vector3Int[] coords = target.gaussianVoxelChunkCoords;
        uint[] occupancy = target.gaussianVoxelChunkBits;
        int chunkCount = target.gaussianVoxelChunkCount;
        int words = VoxelGreedyMesh.WordsForChunk(VoxelGreedyMesh.ChunkSize);
        if (coords == null || occupancy == null || chunkCount <= 0 || coords.Length < chunkCount || occupancy.Length < chunkCount * words)
        {
            error = "점유 복셀이 없습니다. Generate Voxels를 먼저 실행하세요. 기존 Collider는 유지합니다.";
            return false;
        }

        if (target.gaussianVoxelChunkSize != VoxelGreedyMesh.ChunkSize)
        {
            error = "청크 크기가 " + target.gaussianVoxelChunkSize + "입니다. 현재 점유 형식은 4³만 사용합니다. 기존 Collider는 유지합니다.";
            return false;
        }

        if (float.IsNaN(target.gaussianVoxelBakedSize) || float.IsInfinity(target.gaussianVoxelBakedSize) || target.gaussianVoxelBakedSize < 0.01f)
        {
            error = "점유 데이터에 Voxel Size가 없습니다. Generate Voxels를 다시 실행하세요. 값은 바꾸지 않았고 기존 Collider는 유지합니다.";
            return false;
        }

        worldToLocal = target.generatedColliders.worldToLocalMatrix;
        if (!VoxelBoxMerge.TryAcceptTransform(
            worldToLocal.m00, worldToLocal.m01, worldToLocal.m02, worldToLocal.m03,
            worldToLocal.m10, worldToLocal.m11, worldToLocal.m12, worldToLocal.m13,
            worldToLocal.m20, worldToLocal.m21, worldToLocal.m22, worldToLocal.m23,
            out error))
            return false;

        if (Mathf.Abs(target.gaussianVoxelBakedSize - target.gaussianVoxelSize) > 0.0001f)
        {
            sizeNote = " Inspector Voxel Size " + target.gaussianVoxelSize.ToString("F4")
                + "와 다릅니다. 상자는 점유에 기록된 " + target.gaussianVoxelBakedSize.ToString("F4")
                + "을 사용합니다. Inspector 값은 바꾸지 않았습니다.";
        }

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
            error = (string.IsNullOrEmpty(post.Error) ? "점유 후처리를 시작하지 못했습니다." : post.Error) + " 기존 Collider는 유지합니다.";
            return false;
        }

        return true;
    }

    bool BeginPlan(out string error)
    {
        error = string.Empty;
        if (activeCount <= 0 || coords == null || bits == null)
        {
            error = "후처리 후 청크가 없습니다. 기존 Collider는 유지합니다.";
            return false;
        }

        int[] xs = new int[activeCount];
        int[] ys = new int[activeCount];
        int[] zs = new int[activeCount];
        for (int i = 0; i < activeCount; i++)
        {
            xs[i] = coords[i].x;
            ys[i] = coords[i].y;
            zs[i] = coords[i].z;
        }

        plan = new VoxelBoxPlan(xs, ys, zs, bits, activeCount, individual, maxBoxes);
        if (plan.Failed)
        {
            error = plan.Error;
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
            if (failed)
            {
                CleanupSlice();
                return;
            }

            if (Application.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Fail("Play 모드로 바뀌어 상자 생성을 중단했습니다. 이번 임시 객체만 정리하고 기존 Collider는 유지합니다.");
                return;
            }

            if (target == null)
            {
                Fail("대상이 없어 생성을 중단했습니다. 기존 Collider는 유지합니다.");
                return;
            }

            if (target.gaussianVoxelChunkBits != sourceBits || target.gaussianVoxelChunkCoords != sourceCoords)
            {
                Fail("점유 데이터가 바뀌어 생성을 중단했습니다. 기존 Collider는 유지합니다.");
                return;
            }

            if (phase == Phase.Filter || phase == Phase.Dilate || phase == Phase.Erode)
                PostSlice();
            else if (phase == Phase.Plan)
                PlanSlice();
            else if (phase == Phase.Confirm)
                ConfirmSlice();
            else if (phase == Phase.Spawn)
                SpawnSlice();
            else if (phase == Phase.Publish)
                PublishSlice();
            else if (phase == Phase.Quiesce)
                QuiesceSlice();
            else if (phase == Phase.Activate)
                ActivateSlice();
            else if (phase == Phase.Retire)
                RetireSlice();
        }
        catch (Exception error)
        {
            if (failed)
            {
                Debug.LogError("[VoxelBox] 임시 객체 정리 중 예외가 발생했습니다. " + error.Message);
                Close();
                return;
            }

            Fail("BoxCollider 생성 중 예외가 발생했습니다. 이번 임시 객체만 정리하고 기존 Collider는 유지합니다. " + error.Message);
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

    void PostSlice()
    {
        if (phase == Phase.Filter)
        {
            if (!post.FilterStep(40000))
            {
                Fail((string.IsNullOrEmpty(post.Error) ? "고립 복셀 제거에 실패했습니다." : post.Error) + " 기존 Collider는 유지합니다.");
                return;
            }

            progress = 0.02f;
            status = "작은 고립 복셀을 제거합니다. 제거 " + post.Removed + "개";
            if (!post.FilterDone)
                return;
            phase = closeGaps ? Phase.Dilate : Phase.Plan;
            if (phase == Phase.Plan)
                FinishPost();
            return;
        }

        if (phase == Phase.Dilate)
        {
            if (!post.DilateStep(8000))
            {
                Fail((string.IsNullOrEmpty(post.Error) ? "틈 메우기에 실패했습니다." : post.Error) + " 기존 Collider는 유지합니다.");
                return;
            }

            progress = 0.05f;
            status = "반경 1복셀로 팽창합니다. 청크 " + post.ChunkCount + "개";
            if (!post.DilateDone)
                return;
            phase = Phase.Erode;
            return;
        }

        if (!post.ErodeStep(8000))
        {
            Fail((string.IsNullOrEmpty(post.Error) ? "틈 메우기에 실패했습니다." : post.Error) + " 기존 Collider는 유지합니다.");
            return;
        }

        progress = 0.08f;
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
            Fail("후처리 후 청크가 없습니다. 기존 Collider는 유지합니다.");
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
        post = null;
        phase = Phase.Plan;
        if (!BeginPlan(out string error))
            Fail(error);
    }

    void PlanSlice()
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalMilliseconds < FrameMilliseconds && plan != null && !plan.Finished && !plan.Failed)
            plan.Step(4000);
        if (plan == null || plan.Failed)
        {
            Fail(plan == null ? "병합 계획이 없습니다. 기존 Collider는 유지합니다." : plan.Error);
            return;
        }

        if (plan.Counting)
        {
            progress = 0.1f;
            status = "점유 복셀을 셉니다. 청크 " + activeCount + "개 중 " + plan.CountedChunks + "개. 점유 " + plan.Occupied + "개";
            return;
        }

        progress = 0.15f + 0.55f * plan.Covered / Mathf.Max(plan.Occupied, 1);
        status = (individual ? "복셀마다 상자를 계획합니다. " : "직육면체로 병합합니다. ")
            + "점유 " + plan.Occupied + "개, 예정 Collider " + plan.Planned + "개";
        if (!plan.Finished)
            return;
        if (plan.BoxCount <= 0 || plan.Volume != plan.Occupied)
        {
            Fail("병합 부피가 점유 복셀과 같지 않습니다. 기존 Collider는 유지합니다.");
            return;
        }

        plan.ReleaseWorkMemory();
        bits = null;
        phase = Phase.Confirm;
        progress = 0.7f;
        status = "예정 Collider " + plan.BoxCount + "개. 점유 복셀 " + plan.Occupied + "개. 상한 " + maxBoxes + "개";
    }

    void ConfirmSlice()
    {
        if (asked)
            return;
        asked = true;
        bool warn = plan.BoxCount > VoxelBoxMerge.WarnCount;
        bool replace = HasExistingResults(target);
        bool edits = CollectEdits(target, generationId, out string editNote);
        if (warn || replace || edits)
        {
            string message = "예정 Collider는 " + plan.BoxCount + "개, 점유 복셀은 " + plan.Occupied + "개입니다.";
            if (warn)
                message += "\n5,000개를 넘으면 에디터가 느려질 수 있습니다.";
            if (edits)
                message += "\n수동으로 수정, 비활성화 또는 삭제한 BoxCollider가 있습니다. " + editNote;
            if (replace)
                message += "\n계속하면 기존 BoxCollider를 바꾸고, 켜져 있는 MeshCollider는 끕니다. Mesh Asset은 삭제하지 않습니다.";
            message += "\nVoxel Size와 출력 방식은 바꾸지 않습니다.";
            if (!EditorUtility.DisplayDialog("Collider 출력", message, "생성", "취소"))
            {
                Fail("상자 생성을 취소했습니다. 기존 Collider와 Mesh Asset은 유지합니다.");
                return;
            }
        }

        if (!EnsureStaging())
            return;
        phase = Phase.Spawn;
    }

    void SpawnSlice()
    {
        if (!MatrixMatches())
        {
            Fail("생성 중 Transform이 바뀌었습니다. Transform은 되돌리지 않았고 이번 임시 객체만 정리합니다. 기존 Collider는 유지합니다.");
            return;
        }

        if (staging == null && !EnsureStaging())
            return;
        Stopwatch clock = Stopwatch.StartNew();
        int made = 0;
        while (spawnIndex < plan.BoxCount && made < SpawnPerFrame && clock.Elapsed.TotalMilliseconds < FrameMilliseconds)
        {
            if (!CreateOne(spawnIndex))
                return;
            spawnIndex++;
            made++;
        }

        progress = 0.7f + 0.2f * spawnIndex / Mathf.Max(plan.BoxCount, 1);
        status = "BoxCollider를 만듭니다. " + plan.BoxCount + "개 중 " + spawnIndex + "개. 물리에는 아직 참여하지 않습니다.";
        if (spawnIndex < plan.BoxCount)
            return;
        phase = Phase.Publish;
    }

    void PublishSlice()
    {
        if (!MatrixMatches())
        {
            Fail("적용 전에 Transform이 바뀌었습니다. 이번 임시 객체만 정리하고 기존 Collider는 유지합니다.");
            return;
        }

        if (staging == null)
        {
            Fail("임시 상자가 없습니다. 기존 Collider는 유지합니다.");
            return;
        }

        if (created.Count != plan.BoxCount)
        {
            Fail("만든 상자 수 " + created.Count + "와 계획 " + plan.BoxCount + "이 다릅니다. 이번 임시 객체만 정리하고 기존 Collider는 유지합니다.");
            return;
        }

        Stopwatch clock = Stopwatch.StartNew();
        int moved = 0;
        while (publishIndex < created.Count && moved < SpawnPerFrame && clock.Elapsed.TotalMilliseconds < FrameMilliseconds)
        {
            VoxelBoxPart part = created[publishIndex];
            publishIndex++;
            moved++;
            if (part == null)
                continue;
            part.gameObject.SetActive(false);
            part.transform.SetParent(target.generatedColliders, false);
        }

        progress = 0.82f + 0.06f * publishIndex / Mathf.Max(created.Count, 1);
        status = "상자를 배치합니다. " + created.Count + "개 중 " + publishIndex + "개. 아직 충돌하지 않습니다.";
        if (publishIndex < created.Count)
            return;
        phase = Phase.Quiesce;
    }

    void QuiesceSlice()
    {
        if (!meshesSuspended)
        {
            SuspendMeshes(suspendedMeshes);
            meshesSuspended = true;
        }

        if (!previousCollected)
        {
            if (!CollectPreviousSlice())
                return;
            previousCollected = true;
        }

        Stopwatch clock = Stopwatch.StartNew();
        int changed = 0;
        while (quiesceIndex < previousParts.Count && changed < SpawnPerFrame && clock.Elapsed.TotalMilliseconds < FrameMilliseconds)
        {
            VoxelBoxPart part = previousParts[quiesceIndex];
            quiesceIndex++;
            changed++;
            if (part == null)
                continue;
            BoxCollider box = part.GetComponent<BoxCollider>();
            if (box == null || !box.enabled)
                continue;
            box.enabled = false;
            disabledBoxes.Add(box);
        }

        progress = 0.88f + 0.02f * quiesceIndex / Mathf.Max(previousParts.Count, 1);
        status = "이전 BoxCollider를 잠시 끕니다. " + previousParts.Count + "개 중 " + quiesceIndex + "개";
        if (quiesceIndex < previousParts.Count)
            return;
        phase = Phase.Activate;
    }

    bool CollectPreviousSlice()
    {
        Transform root = target.generatedColliders;
        int childCount = root.childCount;
        Stopwatch clock = Stopwatch.StartNew();
        int seen = 0;
        while (childCursor < childCount && seen < SpawnPerFrame && clock.Elapsed.TotalMilliseconds < FrameMilliseconds)
        {
            Transform child = root.GetChild(childCursor);
            childCursor++;
            seen++;
            VoxelBoxPart part = child.GetComponent<VoxelBoxPart>();
            if (part == null || part.generationId == generationId)
                continue;
            previousParts.Add(part);
        }

        progress = 0.88f;
        status = "이전 Collider를 확인합니다. 자식 " + childCount + "개 중 " + childCursor + "개";
        return childCursor >= childCount;
    }

    void ActivateSlice()
    {
        if (!MatrixMatches())
        {
            Fail("적용 전에 Transform이 바뀌었습니다. 이번 임시 객체만 정리하고 기존 Collider는 유지합니다.");
            return;
        }

        Stopwatch clock = Stopwatch.StartNew();
        int changed = 0;
        while (activateIndex < created.Count && changed < SpawnPerFrame && clock.Elapsed.TotalMilliseconds < FrameMilliseconds)
        {
            VoxelBoxPart part = created[activateIndex];
            activateIndex++;
            changed++;
            BoxCollider box = part != null ? part.GetComponent<BoxCollider>() : null;
            if (part == null || box == null || part.generationId != generationId || box.isTrigger || part.GetComponent<Rigidbody>() != null)
            {
                Fail("적용 전 검증에 실패했습니다. 이번 임시 객체만 정리하고 기존 Collider는 유지합니다.");
                return;
            }

            box.enabled = true;
            part.gameObject.SetActive(true);
        }

        progress = 0.9f + 0.08f * activateIndex / Mathf.Max(created.Count, 1);
        status = "BoxCollider를 켭니다. " + created.Count + "개 중 " + activateIndex + "개. 물리 등록을 나눠 합니다.";
        if (activateIndex < created.Count)
            return;
        phase = Phase.Retire;
    }

    void RetireSlice()
    {
        Stopwatch clock = Stopwatch.StartNew();
        int removed = 0;
        while (retireIndex < previousParts.Count && removed < SpawnPerFrame && clock.Elapsed.TotalMilliseconds < FrameMilliseconds)
        {
            VoxelBoxPart part = previousParts[retireIndex];
            retireIndex++;
            removed++;
            if (part != null)
                UnityEngine.Object.DestroyImmediate(part.gameObject);
        }

        progress = 0.98f + 0.02f * retireIndex / Mathf.Max(previousParts.Count, 1);
        status = "이전 BoxCollider를 정리합니다. " + previousParts.Count + "개 중 " + retireIndex + "개. Mesh Asset은 유지합니다.";
        if (retireIndex < previousParts.Count)
            return;
        FinishSuccess();
    }

    void FinishSuccess()
    {
        if (staging != null)
            UnityEngine.Object.DestroyImmediate(staging);
        staging = null;
        target.voxelBoxOccupied = plan.Occupied;
        target.voxelBoxPlanned = plan.BoxCount;
        target.voxelBoxCreated = created.Count;
        target.voxelBoxGenerationId = generationId;
        target.voxelColliderActiveOutput = individual
            ? GaussianPhysicsObject.VoxelColliderOutput.IndividualBoxes
            : GaussianPhysicsObject.VoxelColliderOutput.MergedBoxes;
        target.voxelColliderHasActiveOutput = true;
        target.voxelPostRemoved = postRemoved;
        target.voxelPostAdded = postAdded;
        EditorUtility.SetDirty(target);
        EditorSceneManager.MarkSceneDirty(target.gameObject.scene);
        float ratio = plan.Occupied <= 0 ? 0f : (1f - plan.BoxCount / (float)plan.Occupied) * 100f;
        Debug.Log("[VoxelBox] BoxCollider를 만들었습니다. 출력 "
            + (individual ? "Individual" : "Merged")
            + ", 점유 " + plan.Occupied
            + ", Collider " + created.Count
            + ", 병합률 " + ratio.ToString("F1")
            + "%, VoxelSize " + voxelSize.ToString("F4")
            + "." + sizeNote
            + " 후처리 제거 " + postRemoved + "개, 추가 " + postAdded
            + "개. 기존 Mesh Asset은 삭제하지 않았습니다. 켜져 있던 MeshCollider는 껐습니다. 루트 Transform은 바꾸지 않았습니다.");
        Close();
    }

    bool CreateOne(int index)
    {
        if (!plan.TryGetBox(index, out VoxelBoxPlan.Box box))
        {
            Fail("병합 계획을 읽지 못했습니다. 이번 임시 객체만 정리하고 기존 Collider는 유지합니다.");
            return false;
        }

        if (!VoxelBoxMerge.TryMap(
            m00, m01, m02, m03, m10, m11, m12, m13, m20, m21, m22, m23,
            box.X, box.Y, box.Z, box.SizeX, box.SizeY, box.SizeZ, voxelSize,
            out VoxelBoxMerge.OrientedBox pose, out string error))
        {
            Fail(error);
            return false;
        }

        string objectName = individual
            ? "Voxel_" + box.X + "_" + box.Y + "_" + box.Z
            : "VoxelBox_" + index;
        GameObject colliderObject = new GameObject(objectName);
        colliderObject.transform.SetParent(staging.transform, false);
        colliderObject.transform.localScale = Vector3.one;
        BoxCollider collider = colliderObject.AddComponent<BoxCollider>();
        collider.isTrigger = false;
        collider.enabled = false;
        if (!TryApplyPose(colliderObject.transform, collider, pose, out error))
        {
            Fail(error);
            return false;
        }

        VoxelBoxPart marker = colliderObject.AddComponent<VoxelBoxPart>();
        marker.generationId = generationId;
        marker.index = index;
        marker.minX = box.X;
        marker.minY = box.Y;
        marker.minZ = box.Z;
        marker.sizeX = box.SizeX;
        marker.sizeY = box.SizeY;
        marker.sizeZ = box.SizeZ;
        marker.individual = individual;
        marker.bakedLocalPosition = colliderObject.transform.localPosition;
        marker.bakedLocalRotation = colliderObject.transform.localRotation;
        marker.bakedLocalScale = colliderObject.transform.localScale;
        marker.bakedCenter = collider.center;
        marker.bakedSize = collider.size;
        marker.bakedColliderEnabled = true;
        marker.bakedActive = true;
        colliderObject.isStatic = false;
        created.Add(marker);
        return true;
    }

    bool TryApplyPose(Transform transform, BoxCollider box, VoxelBoxMerge.OrientedBox pose, out string error)
    {
        error = string.Empty;
        Matrix4x4 basis = Matrix4x4.identity;
        basis.SetColumn(0, new Vector4(pose.Ax, pose.Ay, pose.Az, 0f));
        basis.SetColumn(1, new Vector4(pose.Bx, pose.By, pose.Bz, 0f));
        basis.SetColumn(2, new Vector4(pose.Cx, pose.Cy, pose.Cz, 0f));
        Quaternion rotation = basis.rotation;
        Matrix4x4 back = Matrix4x4.Rotate(rotation);
        if (Mathf.Abs(back.m00 - pose.Ax) > 0.01f || Mathf.Abs(back.m10 - pose.Ay) > 0.01f || Mathf.Abs(back.m20 - pose.Az) > 0.01f
            || Mathf.Abs(back.m01 - pose.Bx) > 0.01f || Mathf.Abs(back.m11 - pose.By) > 0.01f || Mathf.Abs(back.m21 - pose.Bz) > 0.01f
            || Mathf.Abs(back.m02 - pose.Cx) > 0.01f || Mathf.Abs(back.m12 - pose.Cy) > 0.01f || Mathf.Abs(back.m22 - pose.Cz) > 0.01f
            || float.IsNaN(pose.Px) || float.IsNaN(pose.SizeX))
        {
            error = "BoxCollider 회전을 부모 좌표에 맞추지 못했습니다. 이번 임시 객체만 정리하고 기존 Collider는 유지합니다.";
            return false;
        }

        transform.localPosition = new Vector3(pose.Px, pose.Py, pose.Pz);
        transform.localRotation = rotation;
        transform.localScale = Vector3.one;
        box.center = Vector3.zero;
        box.size = new Vector3(Mathf.Abs(pose.SizeX), Mathf.Abs(pose.SizeY), Mathf.Abs(pose.SizeZ));
        return true;
    }

    bool EnsureStaging()
    {
        if (staging != null)
            return true;
        if (target == null || target.generatedColliders == null)
        {
            Fail("GeneratedColliders가 없습니다. 기존 Collider는 유지합니다.");
            return false;
        }

        staging = new GameObject(StagingName);
        staging.transform.SetParent(target.generatedColliders, false);
        staging.transform.localPosition = Vector3.zero;
        staging.transform.localRotation = Quaternion.identity;
        staging.transform.localScale = Vector3.one;
        staging.SetActive(false);
        staging.hideFlags = HideFlags.HideInHierarchy;
        return true;
    }

    struct MeshSuspend
    {
        public GameObject Object;
        public bool WasActive;
        public MeshCollider Collider;
        public bool ColliderEnabled;
    }

    void SuspendMeshes(List<MeshSuspend> suspended)
    {
        VoxelColliderPart[] parts = target.generatedColliders.GetComponentsInChildren<VoxelColliderPart>(true);
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] == null)
                continue;
            GameObject meshObject = parts[i].gameObject;
            MeshCollider mesh = parts[i].GetComponent<MeshCollider>();
            suspended.Add(new MeshSuspend
            {
                Object = meshObject,
                WasActive = meshObject.activeSelf,
                Collider = mesh,
                ColliderEnabled = mesh != null && mesh.enabled
            });
            if (mesh != null)
                mesh.enabled = false;
            if (meshObject.activeSelf)
                meshObject.SetActive(false);
        }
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

    static bool Nearly(float a, float b)
    {
        return Mathf.Abs(a - b) <= 0.0001f;
    }

    static bool Differs(VoxelBoxPart part)
    {
        BoxCollider box = part.GetComponent<BoxCollider>();
        if (box == null)
            return true;
        Quaternion bakedRotation = part.bakedLocalRotation;
        Quaternion currentRotation = part.transform.localRotation;
        Vector3 bakedPosition = part.bakedLocalPosition;
        Vector3 currentPosition = part.transform.localPosition;
        Vector3 bakedScale = part.bakedLocalScale;
        Vector3 currentScale = part.transform.localScale;
        Vector3 bakedCenter = part.bakedCenter;
        Vector3 currentCenter = box.center;
        Vector3 bakedSize = part.bakedSize;
        Vector3 currentSize = box.size;
        VoxelBoxMerge.Snapshot baked = new VoxelBoxMerge.Snapshot
        {
            Px = bakedPosition.x,
            Py = bakedPosition.y,
            Pz = bakedPosition.z,
            Qx = bakedRotation.x,
            Qy = bakedRotation.y,
            Qz = bakedRotation.z,
            Qw = bakedRotation.w,
            Sx = bakedScale.x,
            Sy = bakedScale.y,
            Sz = bakedScale.z,
            Cx = bakedCenter.x,
            Cy = bakedCenter.y,
            Cz = bakedCenter.z,
            Bx = bakedSize.x,
            By = bakedSize.y,
            Bz = bakedSize.z,
            ColliderEnabled = part.bakedColliderEnabled,
            Active = part.bakedActive
        };
        VoxelBoxMerge.Snapshot current = new VoxelBoxMerge.Snapshot
        {
            Px = currentPosition.x,
            Py = currentPosition.y,
            Pz = currentPosition.z,
            Qx = currentRotation.x,
            Qy = currentRotation.y,
            Qz = currentRotation.z,
            Qw = currentRotation.w,
            Sx = currentScale.x,
            Sy = currentScale.y,
            Sz = currentScale.z,
            Cx = currentCenter.x,
            Cy = currentCenter.y,
            Cz = currentCenter.z,
            Bx = currentSize.x,
            By = currentSize.y,
            Bz = currentSize.z,
            ColliderEnabled = box.enabled,
            Active = part.gameObject.activeSelf
        };
        return VoxelBoxMerge.SnapshotDiffers(baked, current);
    }

    static bool IsStaging(VoxelBoxPart part)
    {
        return part.transform.parent != null && part.transform.parent.name == StagingName;
    }

    static int CountBoxes(GaussianPhysicsObject target, bool active)
    {
        if (target == null || target.generatedColliders == null)
            return 0;
        VoxelBoxPart[] parts = target.generatedColliders.GetComponentsInChildren<VoxelBoxPart>(true);
        int count = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] != null && parts[i].gameObject.activeInHierarchy == active && !IsStaging(parts[i]))
                count++;
        }

        return count;
    }

    static int CountMeshes(GaussianPhysicsObject target, bool active)
    {
        if (target == null || target.generatedColliders == null)
            return 0;
        VoxelColliderPart[] parts = target.generatedColliders.GetComponentsInChildren<VoxelColliderPart>(true);
        int count = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] != null && parts[i].gameObject.activeInHierarchy == active)
                count++;
        }

        return count;
    }

    void Fail(string message)
    {
        if (failed || closed)
            return;
        failed = true;
        RestoreSuspended();
        cleanIndex = created.Count;
        if (message.IndexOf("취소", StringComparison.Ordinal) >= 0)
            Debug.LogWarning("[VoxelBox] " + message);
        else
            Debug.LogError("[VoxelBox] " + message);
        if (created.Count == 0 && staging == null)
            Close();
        else
        {
            progress = 0.99f;
            status = "임시 상자를 정리합니다. " + created.Count + "개. 기존 Collider와 Mesh Asset은 유지합니다.";
        }
    }

    void CleanupSlice()
    {
        Stopwatch clock = Stopwatch.StartNew();
        int removed = 0;
        while (cleanIndex > 0 && removed < SpawnPerFrame && clock.Elapsed.TotalMilliseconds < FrameMilliseconds)
        {
            cleanIndex--;
            VoxelBoxPart part = created[cleanIndex];
            if (part != null)
                UnityEngine.Object.DestroyImmediate(part.gameObject);
            removed++;
        }

        status = "임시 상자를 정리합니다. 남은 " + cleanIndex + "개. 기존 Collider와 Mesh Asset은 유지합니다.";
        if (cleanIndex > 0)
            return;
        if (staging != null)
            UnityEngine.Object.DestroyImmediate(staging);
        staging = null;
        Close();
    }

    void RestoreSuspended()
    {
        for (int i = 0; i < suspendedMeshes.Count; i++)
        {
            MeshSuspend state = suspendedMeshes[i];
            if (state.Collider != null)
                state.Collider.enabled = state.ColliderEnabled;
            if (state.Object != null && state.WasActive)
                state.Object.SetActive(true);
        }

        suspendedMeshes.Clear();
        for (int i = 0; i < disabledBoxes.Count; i++)
        {
            if (disabledBoxes[i] != null)
                disabledBoxes[i].enabled = true;
        }

        disabledBoxes.Clear();
    }

    void DiscardAttempt()
    {
        if (target != null && target.generatedColliders != null && !string.IsNullOrEmpty(generationId))
        {
            VoxelBoxPart[] parts = target.generatedColliders.GetComponentsInChildren<VoxelBoxPart>(true);
            for (int i = parts.Length - 1; i >= 0; i--)
            {
                if (parts[i] != null && parts[i].generationId == generationId)
                    UnityEngine.Object.DestroyImmediate(parts[i].gameObject);
            }
        }

        if (staging != null)
            UnityEngine.Object.DestroyImmediate(staging);
        staging = null;
    }

    void Close()
    {
        if (closed)
            return;
        closed = true;
        EditorApplication.update -= tick;
        if (current == this)
            current = null;
        plan = null;
        post = null;
        bits = null;
        SceneView.RepaintAll();
        InternalEditorUtility.RepaintAllViews();
    }
}
