using System;
using GaussianSplatting.Runtime;
using GsPhysicsToolkit.Core;
using GsPhysicsToolkit.Physics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

[InitializeOnLoad]
[CustomEditor(typeof(GaussianPhysicsObject))]
public class GaussianPhysicsObjectEditor : UnityEditor.Editor
{
    const string UnityBoxGizmoSuppressedKey = "GsPhysics.UnityBoxGizmoSuppressed";
    const string UnityBoxGizmoWasEnabledKey = "GsPhysics.UnityBoxGizmoWasEnabled";

    static GaussianPhysicsObjectEditor()
    {
        SceneView.duringSceneGui += _ => SyncUnityBoxColliderGizmos();
    }
    const string DensityShaderPath = "Packages/com.3dgs.physics-toolkit/Shaders/DensityKernel.compute";
    const string VoxelShaderPath = "Packages/com.3dgs.physics-toolkit/Shaders/GaussianVoxelKernel.compute";
    const string ShaderSplatsGuid = "ed800126ae8844a67aad1974ddddd59c";
    const string ShaderCompositeGuid = "7e184af7d01193a408eb916d8acafff9";
    const string ShaderDebugPointsGuid = "b44409fc67214394f8f47e4e2648425e";
    const string ShaderDebugBoxesGuid = "4006f2680fd7c8b4cbcb881454c782be";
    const string SplatUtilitiesGuid = "ec84f78b836bd4f96a105d6b804f08bd";

    public override void OnInspectorGUI()
    {
        GaussianPhysicsObject physicsObject = (GaussianPhysicsObject)target;
        if (physicsObject.colliderMode == GaussianPhysicsObject.ColliderGenerationMode.VoxelCollision)
        {
            DrawVoxelCollisionInspector(physicsObject);
            return;
        }

        DrawDefaultInspector();
        EditorGUILayout.HelpBox(
            "Legacy는 중심점 개수로 복셀을 채웁니다. Surface와 Gaussian-Aware Collider는 같은 PCA 설정을 사용합니다. 루트는 바꾸지 않습니다.",
            MessageType.Info);

        EditorGUILayout.LabelField("추정 법선", physicsObject.estimatedNormal.ToString("F3"));
        EditorGUILayout.LabelField("지면 기울기", $"{physicsObject.tiltDegrees:F1}°");
        EditorGUILayout.LabelField("지지 비율", physicsObject.supportRatio.ToString("F3"));
        EditorGUILayout.LabelField("보정 Euler", physicsObject.appliedEuler.ToString("F1"));
        EditorGUILayout.LabelField("보정 적용", physicsObject.levelingApplied ? "예" : "아니오");

        if (GUILayout.Button("Hierarchy 구성 및 Collider 생성"))
            PrepareAndGenerate(physicsObject);

        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Apply Leveling"))
        {
            Undo.RecordObject(physicsObject.transform, "Apply Leveling");
            Undo.RecordObject(physicsObject, "Apply Leveling");
            physicsObject.ApplyLeveling(true);
            MarkEdited(physicsObject);
        }
        if (GUILayout.Button("Reset Leveling"))
        {
            Undo.RecordObject(physicsObject.transform, "Reset Leveling");
            Undo.RecordObject(physicsObject, "Reset Leveling");
            physicsObject.ResetLeveling();
            MarkEdited(physicsObject);
        }
        EditorGUILayout.EndHorizontal();

        if (GUILayout.Button("Apply Manual Euler"))
        {
            Undo.RecordObject(physicsObject.transform, "Apply Manual Leveling");
            Undo.RecordObject(physicsObject, "Apply Manual Leveling");
            physicsObject.ApplyManualLeveling(true);
            MarkEdited(physicsObject);
        }

        if (GUILayout.Button("정렬 검증"))
        {
            Undo.RecordObject(physicsObject, "Validate Alignment");
            physicsObject.ValidateAlignment();
            MarkEdited(physicsObject);
            SceneView.RepaintAll();
        }

        if (physicsObject.GetComponent<CollisionDebugMode>() == null)
        {
            if (GUILayout.Button("Collision Debug Mode 컴포넌트 추가"))
            {
                CollisionDebugMode debugMode = Undo.AddComponent<CollisionDebugMode>(physicsObject.gameObject);
                debugMode.physicsObject = physicsObject;
                MarkEdited(physicsObject);
            }
        }
    }

    public static GameObject CreateLinkedObject(
        SplatData splatData,
        GaussianSplatAsset gaussianAsset,
        bool autoLevel,
        GaussianPhysicsObject.ColliderGenerationMode colliderMode = GaussianPhysicsObject.ColliderGenerationMode.Legacy)
    {
        GameObject root = new GameObject($"GaussianPhysicsObject_{splatData.name}");
        GaussianPhysicsObject physicsObject = root.AddComponent<GaussianPhysicsObject>();
        physicsObject.splatData = splatData;
        physicsObject.gaussianAsset = gaussianAsset;
        physicsObject.colliderMode = colliderMode;
        physicsObject.autoLevel = colliderMode == GaussianPhysicsObject.ColliderGenerationMode.Legacy && autoLevel;
        PrepareAndGenerate(physicsObject);
        return root;
    }

    static string CurrentOutputLabel(GaussianPhysicsObject physicsObject)
    {
        if (VoxelBoxBuildSession.ActiveBoxCount(physicsObject) > 0)
        {
            GaussianPhysicsObject.VoxelColliderOutput active = physicsObject.voxelColliderActiveOutput;
            if (active == GaussianPhysicsObject.VoxelColliderOutput.Mesh)
                active = GaussianPhysicsObject.VoxelColliderOutput.MergedBoxes;
            return OutputName(active);
        }

        if (VoxelBoxBuildSession.ActiveMeshCount(physicsObject) > 0)
            return "MeshCollider (Optimized)";
        if (VoxelBoxBuildSession.InactiveMeshCount(physicsObject) > 0)
            return "MeshCollider (Optimized, 비활성)";
        return "없음";
    }

    static string OutputName(GaussianPhysicsObject.VoxelColliderOutput output)
    {
        switch (output)
        {
            case GaussianPhysicsObject.VoxelColliderOutput.MergedBoxes:
                return "Merged BoxCollider (Editable)";
            case GaussianPhysicsObject.VoxelColliderOutput.IndividualBoxes:
                return "Individual BoxCollider (Per Voxel)";
            default:
                return "MeshCollider (Optimized)";
        }
    }

    static string MergeRatioLabel(int occupied, int colliders, bool boxOutput)
    {
        if (!boxOutput || occupied <= 0 || colliders <= 0)
            return "해당 없음";
        float ratio = (1f - colliders / (float)occupied) * 100f;
        float each = occupied / (float)colliders;
        return ratio.ToString("F1") + "% (" + each.ToString("F1") + " 복셀/상자)";
    }

    void DrawVoxelCollisionInspector(GaussianPhysicsObject physicsObject)
    {
        serializedObject.Update();
        EditorGUILayout.PropertyField(serializedObject.FindProperty("colliderMode"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("splatData"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("gaussianAsset"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("gaussianVoxelSize"), new GUIContent("Voxel Size"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("voxelOpacityThreshold"), new GUIContent("Voxel Opacity Threshold"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showGaussianVoxelPreview"), new GUIContent("Show Voxel Preview"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showVoxelColliderPreview"), new GUIContent("Show Collider Preview"));
        EditorGUI.BeginDisabledGroup(!serializedObject.FindProperty("showVoxelColliderPreview").boolValue);
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showVoxelColliderFaces"), new GUIContent("Show Collider Faces"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showVoxelColliderEdges"), new GUIContent("Show Collider Edges"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("voxelColliderFaceColor"), new GUIContent("Collider Face Color"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("voxelColliderFaceOpacity"), new GUIContent("Collider Face Opacity"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("voxelColliderEdgeColor"), new GUIContent("Collider Edge Color"));
        EditorGUI.EndDisabledGroup();
        EditorGUILayout.HelpBox(
            "Faces/Edges는 Merged·Individual BoxCollider Scene Preview에만 적용됩니다. MeshCollider Preview와 충돌 디버깅 색은 바꾸지 않습니다. Preview가 켜진 채로 이 오브젝트를 선택하면 Unity 기본 BoxCollider Gizmo를 숨겨 중복 와이어를 막습니다.",
            MessageType.None);
        EditorGUILayout.PropertyField(serializedObject.FindProperty("removeIsolatedVoxels"), new GUIContent("Remove Isolated Voxels"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("closeSmallGaps"), new GUIContent("Close Small Gaps"));
        EditorGUILayout.PropertyField(
            serializedObject.FindProperty("voxelColliderOutput"),
            new GUIContent("Collider Output Type", "다음 Generate Colliders에 사용할 출력입니다. 바꾸는 것만으로 기존 Collider를 지우거나 다시 만들지 않습니다."));
        EditorGUILayout.PropertyField(
            serializedObject.FindProperty("voxelBoxMaxCount"),
            new GUIContent("Max Box Collider Count", "BoxCollider 출력의 최대 개수입니다. 기본값은 100000입니다. 넘으면 생성하지 않으며 Voxel Size나 출력 방식은 바꾸지 않습니다."));
        serializedObject.ApplyModifiedProperties();

        EditorGUILayout.HelpBox(
            "점유는 복셀 중심에서 opacity * exp(-0.5 * d^2)를 합산해 Voxel Opacity Threshold 이상인지로 결정합니다. 입력 개수와 관계없이 배치로 같은 격자에 누적한 뒤 한 번만 점유를 판정합니다. Generate Colliders는 그 후처리 복사본으로 아래 출력 형식을 만듭니다. 기본값은 MeshCollider입니다. Voxel Size와 루트 Transform은 바꾸지 않습니다.",
            MessageType.Info);
        bool voxelRunning = VoxelCollisionSession.IsRunning;
        bool colliderRunning = VoxelColliderBuildSession.IsRunning && physicsObject.voxelColliderOutput == GaussianPhysicsObject.VoxelColliderOutput.Mesh;
        bool boxRunning = VoxelBoxBuildSession.IsRunning;
        bool running = voxelRunning || colliderRunning || boxRunning || VoxelColliderBuildSession.IsRunning;
        bool playing = Application.isPlaying;
        EditorGUILayout.LabelField("현재 출력", CurrentOutputLabel(physicsObject));
        EditorGUILayout.LabelField("점유 복셀", physicsObject.gaussianVoxelOccupied.ToString());
        EditorGUILayout.LabelField("청크", physicsObject.gaussianVoxelChunkCount.ToString());
        EditorGUILayout.LabelField("노출면", physicsObject.gaussianVoxelExposedFaces.ToString());
        long shownBytes = voxelRunning ? VoxelCollisionSession.AllocatedBytes : physicsObject.gaussianVoxelAllocatedBytes;
        EditorGUILayout.LabelField("할당 메모리", (shownBytes / (1024f * 1024f)).ToString("F1") + " MB");
        EditorGUILayout.LabelField("전체 검사", (voxelRunning ? VoxelCollisionSession.TotalTests : physicsObject.gaussianVoxelTotalTests).ToString());
        EditorGUILayout.LabelField("메시 정점", (colliderRunning ? VoxelColliderBuildSession.PlannedVertices : physicsObject.voxelColliderVertices).ToString());
        EditorGUILayout.LabelField("메시 삼각형", (colliderRunning ? VoxelColliderBuildSession.PlannedTriangles : physicsObject.voxelColliderTriangles).ToString());
        EditorGUILayout.LabelField("메시 분할", (colliderRunning ? VoxelColliderBuildSession.PlannedParts : physicsObject.voxelColliderParts).ToString());
        EditorGUILayout.LabelField("후처리 제거", physicsObject.voxelPostRemoved.ToString());
        EditorGUILayout.LabelField("후처리 추가", physicsObject.voxelPostAdded.ToString());
        int occupiedBefore = boxRunning ? VoxelBoxBuildSession.Occupied : physicsObject.voxelBoxOccupied;
        int expected = boxRunning ? VoxelBoxBuildSession.Planned : physicsObject.voxelBoxPlanned;
        int created = boxRunning ? VoxelBoxBuildSession.Created : physicsObject.voxelBoxCreated;
        if (!boxRunning && VoxelBoxBuildSession.ActiveBoxCount(physicsObject) == 0)
        {
            expected = colliderRunning ? VoxelColliderBuildSession.PlannedParts : physicsObject.voxelColliderParts;
            created = physicsObject.voxelColliderParts;
            occupiedBefore = 0;
        }

        EditorGUILayout.LabelField("예상 Collider", expected.ToString());
        EditorGUILayout.LabelField("생성된 Collider", created.ToString());
        EditorGUILayout.LabelField("병합 전 점유 복셀", occupiedBefore > 0 ? occupiedBefore.ToString() : "—");
        EditorGUILayout.LabelField("병합률", MergeRatioLabel(occupiedBefore, expected, boxRunning || VoxelBoxBuildSession.ActiveBoxCount(physicsObject) > 0));
        int inactiveMeshes = VoxelBoxBuildSession.InactiveMeshCount(physicsObject);
        int inactiveBoxes = VoxelBoxBuildSession.InactiveBoxCount(physicsObject);
        if (inactiveMeshes > 0)
            EditorGUILayout.HelpBox("비활성 MeshCollider " + inactiveMeshes + "개가 남아 있습니다. Mesh Asset은 삭제하지 않았습니다.", MessageType.None);
        if (inactiveBoxes > 0)
            EditorGUILayout.HelpBox("비활성 BoxCollider " + inactiveBoxes + "개가 남아 있습니다. 자동으로 지우지 않습니다.", MessageType.None);
        if (VoxelBoxBuildSession.HasManualEdits(physicsObject))
            EditorGUILayout.HelpBox("수동으로 수정하거나 끈 BoxCollider가 있습니다. 다시 생성하려면 확인이 필요합니다.", MessageType.Warning);
        if (voxelRunning)
        {
            EditorGUILayout.LabelField("이번 배치 검사", VoxelCollisionSession.BatchTests.ToString());
            EditorGUI.ProgressBar(EditorGUILayout.GetControlRect(), VoxelCollisionSession.Progress, VoxelCollisionSession.Status);
        }
        else if (boxRunning)
        {
            EditorGUI.ProgressBar(EditorGUILayout.GetControlRect(), VoxelBoxBuildSession.Progress, VoxelBoxBuildSession.Status);
        }
        else if (colliderRunning || VoxelColliderBuildSession.IsRunning)
        {
            EditorGUI.ProgressBar(EditorGUILayout.GetControlRect(), VoxelColliderBuildSession.Progress, VoxelColliderBuildSession.Status);
        }
        else if (physicsObject.gaussianVoxelPreviewMesh != null || physicsObject.voxelColliderParts > 0)
        {
            EditorGUILayout.HelpBox("초록색은 복셀 노출면 미리보기입니다. 파란색은 실제 충돌 메시입니다. 둘 다 내부 면은 그리지 않습니다.", MessageType.None);
        }

        bool hasOccupancy = physicsObject.gaussianVoxelChunkBits != null && physicsObject.gaussianVoxelChunkCount > 0;
        EditorGUI.BeginDisabledGroup(running || playing);
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Generate Voxels"))
            StartVoxelCollision(physicsObject);
        if (GUILayout.Button("Clear Voxels"))
        {
            physicsObject.ClearGaussianVoxelPreview();
            SceneView.RepaintAll();
        }
        EditorGUILayout.EndHorizontal();
        EditorGUILayout.BeginHorizontal();
        EditorGUI.BeginDisabledGroup(!hasOccupancy);
        if (GUILayout.Button("Generate Colliders"))
        {
            if (physicsObject.voxelColliderOutput == GaussianPhysicsObject.VoxelColliderOutput.Mesh
                && VoxelBoxBuildSession.ActiveBoxCount(physicsObject) > 0
                && !EditorUtility.DisplayDialog(
                    "Collider 출력",
                    "켜져 있는 BoxCollider가 있습니다. MeshCollider 생성이 성공하면 상자는 끄기만 하고 지우지 않습니다. 수동 수정은 오브젝트에 남습니다. 계속할까요?",
                    "계속",
                    "취소"))
                return;
            VoxelColliderBuildSession.Start(physicsObject);
        }
        EditorGUI.EndDisabledGroup();
        if (GUILayout.Button("Clear Colliders"))
        {
            if (VoxelBoxBuildSession.HasManualEdits(physicsObject)
                && !EditorUtility.DisplayDialog(
                    "Collider 출력",
                    "수동으로 수정하거나 끈 BoxCollider도 지웁니다. 이 버튼은 기존처럼 이 오브젝트의 Mesh Asset도 지웁니다. 계속할까요?",
                    "지우기",
                    "취소"))
                return;
            VoxelColliderBuildSession.Clear(physicsObject);
            VoxelBoxBuildSession.ClearBoxes(physicsObject);
            SceneView.RepaintAll();
        }
        EditorGUILayout.EndHorizontal();
        EditorGUI.EndDisabledGroup();
        EditorGUI.BeginDisabledGroup(!running);
        if (GUILayout.Button("Cancel"))
        {
            if (VoxelBoxBuildSession.IsRunning)
                VoxelBoxBuildSession.Cancel();
            if (VoxelColliderBuildSession.IsRunning)
                VoxelColliderBuildSession.Cancel();
            if (voxelRunning)
                VoxelCollisionSession.Cancel();
        }
        EditorGUI.EndDisabledGroup();
    }

    [MenuItem("Gaussian Tool/Check Voxel Occupancy")]
    static void CheckVoxelOccupancy()
    {
        ComputeShader shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(VoxelShaderPath);
        VoxelCollisionSession.RunSyntheticCheck(shader);
    }

    [MenuItem("Gaussian Tool/Check Voxel Collider Mesh")]
    static void CheckVoxelColliderMesh()
    {
        bool meshOk = VoxelGreedyMesh.RunChecks(out string meshReport);
        bool batchOk = VoxelBatchPolicy.RunChecks(out string batchReport);
        bool postOk = VoxelOccupancyPost.RunChecks(out string postReport);
        bool boxOk = VoxelBoxMerge.RunChecks(out string boxReport);
        string report = meshReport + batchReport + postReport + boxReport;
        if (meshOk && batchOk && postOk && boxOk)
            Debug.Log("[VoxelCollider] 합성 메시 검증을 통과했습니다.\n" + report);
        else
            Debug.LogError("[VoxelCollider] 합성 메시 검증에 실패했습니다.\n" + report);
    }

    static void StartVoxelCollision(GaussianPhysicsObject physicsObject)
    {
        if (Application.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
        {
            Debug.LogWarning("[VoxelCollision] Play 모드에서는 복셀화와 충돌 메시 생성을 실행하지 않습니다. 저장된 MeshCollider를 유지합니다.");
            return;
        }

        try
        {
            physicsObject.EnsureHierarchy();
            physicsObject.AlignTransforms();
            if (physicsObject.splatRenderer != null)
                physicsObject.splatRenderer.m_Asset = physicsObject.gaussianAsset;
            EnsureRendererResources(physicsObject.splatRenderer);
            if (physicsObject.splatRenderer == null)
            {
                Debug.LogError("[VoxelCollision] 렌더러가 없습니다. 기존 Collider와 이전 미리보기를 유지합니다.");
                return;
            }

            ComputeShader shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(VoxelShaderPath);
            if (shader == null || !shader.HasKernel("CSOpacity") || !shader.HasKernel("CSClear"))
            {
                Debug.LogError("[VoxelCollision] GaussianVoxelKernel의 점유 커널이 없습니다. 기존 Collider와 이전 미리보기를 유지합니다.");
                return;
            }

            VoxelCollisionSession.Start(
                physicsObject,
                physicsObject.splatData,
                physicsObject.splatRenderer.transform.localToWorldMatrix,
                physicsObject.gaussianVoxelSize,
                physicsObject.voxelOpacityThreshold,
                shader);
        }
        catch (Exception error)
        {
            Debug.LogError("[VoxelCollision] 복셀 계산을 시작하지 못했습니다. 기존 Collider와 이전 미리보기를 유지합니다. " + error.Message);
        }
    }

    public static void PrepareAndGenerate(GaussianPhysicsObject physicsObject)
    {
        physicsObject.EnsureHierarchy();
        AssignDensityShader(physicsObject.density);
        EnsureRendererResources(physicsObject.splatRenderer);
        physicsObject.BuildAndGenerate();

        EditorUtility.SetDirty(physicsObject);
        if (physicsObject.splatRenderer != null)
            EditorUtility.SetDirty(physicsObject.splatRenderer);
        if (physicsObject.density != null)
            EditorUtility.SetDirty(physicsObject.density);
        MarkEdited(physicsObject);
    }

    static void SyncUnityBoxColliderGizmos()
    {
        bool hide = ShouldHideUnityBoxColliderGizmos();
        bool suppressed = SessionState.GetBool(UnityBoxGizmoSuppressedKey, false);
        if (hide)
        {
            if (suppressed)
                return;
            SessionState.SetBool(UnityBoxGizmoWasEnabledKey, TryGetBoxColliderGizmoEnabled());
            SessionState.SetBool(UnityBoxGizmoSuppressedKey, true);
            GizmoUtility.SetGizmoEnabled(typeof(BoxCollider), false, false);
            return;
        }

        if (!suppressed)
            return;
        GizmoUtility.SetGizmoEnabled(typeof(BoxCollider), SessionState.GetBool(UnityBoxGizmoWasEnabledKey, true), false);
        SessionState.SetBool(UnityBoxGizmoSuppressedKey, false);
    }

    static bool ShouldHideUnityBoxColliderGizmos()
    {
        GaussianPhysicsObject[] objects = UnityEngine.Object.FindObjectsByType<GaussianPhysicsObject>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        for (int i = 0; i < objects.Length; i++)
        {
            GaussianPhysicsObject physicsObject = objects[i];
            if (physicsObject == null || !physicsObject.showVoxelColliderPreview)
                continue;
            if (physicsObject.colliderMode != GaussianPhysicsObject.ColliderGenerationMode.VoxelCollision)
                continue;
            if (physicsObject.voxelBoxCreated <= 0)
                continue;
            if (physicsObject.voxelColliderActiveOutput == GaussianPhysicsObject.VoxelColliderOutput.MergedBoxes
                || physicsObject.voxelColliderActiveOutput == GaussianPhysicsObject.VoxelColliderOutput.IndividualBoxes)
                return true;
        }

        return false;
    }

    static bool TryGetBoxColliderGizmoEnabled()
    {
        if (GizmoUtility.TryGetGizmoInfo(typeof(BoxCollider), out GizmoInfo info))
            return info.gizmoEnabled;
        return true;
    }

    static void MarkEdited(GaussianPhysicsObject physicsObject)
    {
        EditorUtility.SetDirty(physicsObject);
        EditorUtility.SetDirty(physicsObject.transform);
        EditorSceneManager.MarkSceneDirty(physicsObject.gameObject.scene);
    }

    public static void AssignDensityShader(DensityCompute density)
    {
        if (density == null || density.densityShader != null)
            return;

        density.densityShader = AssetDatabase.LoadAssetAtPath<ComputeShader>(DensityShaderPath);
    }

    public static void EnsureRendererResources(GaussianSplatRenderer renderer)
    {
        if (renderer == null)
            return;

        renderer.m_ShaderSplats ??= Load<Shader>(ShaderSplatsGuid);
        renderer.m_ShaderComposite ??= Load<Shader>(ShaderCompositeGuid);
        renderer.m_ShaderDebugPoints ??= Load<Shader>(ShaderDebugPointsGuid);
        renderer.m_ShaderDebugBoxes ??= Load<Shader>(ShaderDebugBoxesGuid);
        renderer.m_CSSplatUtilities ??= Load<ComputeShader>(SplatUtilitiesGuid);
    }

    static T Load<T>(string guid) where T : UnityEngine.Object
    {
        string path = AssetDatabase.GUIDToAssetPath(guid);
        T asset = AssetDatabase.LoadAssetAtPath<T>(path);
        if (asset == null)
            Debug.LogError($"[GaussianPhysicsObject] 패키지 리소스를 찾지 못했습니다. GUID {guid}");
        return asset;
    }
}
