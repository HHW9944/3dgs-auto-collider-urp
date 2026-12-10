using GsPhysicsToolkit.Physics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

[CustomEditor(typeof(CollisionDebugMode))]
public class CollisionDebugModeEditor : UnityEditor.Editor
{
    static readonly Color SelectedEditableColor = new Color(1f, 0.92f, 0.16f, 1f);
    static GUIStyle labelStyle;

    [DrawGizmo(GizmoType.Selected | GizmoType.NonSelected | GizmoType.Active)]
    static void DrawHitLabel(CollisionDebugMode mode, GizmoType gizmoType)
    {
        if (mode == null || !mode.enableCollisionDebugMode || !mode.ShouldDrawHit || string.IsNullOrEmpty(mode.HitLabel))
            return;

        Handles.zTest = CompareFunction.LessEqual;
        EnsureLabelStyle();
        string text = mode.HitLabel;
        if (mode.TryDescribeVoxel(mode.HitCollider, out string voxelText))
            text += voxelText;
        Handles.Label(mode.HitPoint, text, labelStyle);
    }

    [DrawGizmo(GizmoType.Selected | GizmoType.NonSelected | GizmoType.Active)]
    static void DrawSelectedEditableCollider(CollisionDebugMode mode, GizmoType gizmoType)
    {
        if (mode == null || !mode.enableCollisionDebugMode || !mode.enableVoxelCollisionDebug || !mode.showSelectedEditableCollider)
            return;

        Transform[] selected = Selection.transforms;
        if (selected == null || selected.Length == 0)
            return;

        Handles.zTest = CompareFunction.LessEqual;
        Matrix4x4 previousMatrix = Gizmos.matrix;
        Color previousColor = Gizmos.color;
        Gizmos.color = SelectedEditableColor;
        for (int i = 0; i < selected.Length; i++)
        {
            Transform target = selected[i];
            if (target == null)
                continue;

            VoxelBoxPart part = target.GetComponent<VoxelBoxPart>();
            if (part == null || part.individual)
                continue;

            BoxCollider box = target.GetComponent<BoxCollider>();
            if (box == null)
                continue;

            Gizmos.matrix = box.transform.localToWorldMatrix;
            Gizmos.DrawWireCube(box.center, box.size);
            Gizmos.matrix = Matrix4x4.identity;
            Vector3 world = box.transform.TransformPoint(box.center);
            Vector3 axisX = box.transform.TransformVector(new Vector3(box.size.x * 0.5f, 0f, 0f));
            Vector3 axisY = box.transform.TransformVector(new Vector3(0f, box.size.y * 0.5f, 0f));
            Vector3 axisZ = box.transform.TransformVector(new Vector3(0f, 0f, box.size.z * 0.5f));
            Gizmos.color = new Color(0.95f, 0.2f, 0.2f, 1f);
            Gizmos.DrawLine(world, world + axisX);
            Gizmos.color = new Color(0.2f, 0.9f, 0.25f, 1f);
            Gizmos.DrawLine(world, world + axisY);
            Gizmos.color = new Color(0.25f, 0.45f, 1f, 1f);
            Gizmos.DrawLine(world, world + axisZ);
            Gizmos.color = SelectedEditableColor;
            if (!mode.showVoxelColliderInformation)
                continue;

            EnsureLabelStyle();
            Handles.Label(
                world,
                box.name + "\nVoxelMerged\nworld " + world.ToString("F3") + "\ncenter " + box.center.ToString("F3") + "\nsize " + box.size.ToString("F3"),
                labelStyle);
        }

        Gizmos.matrix = previousMatrix;
        Gizmos.color = previousColor;
    }

    static void EnsureLabelStyle()
    {
        if (labelStyle != null)
            return;

        labelStyle = new GUIStyle(EditorStyles.boldLabel);
        labelStyle.normal.textColor = new Color(1f, 0.95f, 0.4f);
        labelStyle.fontSize = 12;
    }

    public override void OnInspectorGUI()
    {
        serializedObject.Update();

        EditorGUILayout.HelpBox(
            "Enable Collision Debug Mode가 꺼져 있으면 충돌 추적, 디버그 와이어, 로그, OrangeFallback 실험을 하지 않습니다. 기존 Collider Gizmo는 GaussianPhysicsObject의 Draw Collider Mode Gizmos 설정을 그대로 따릅니다. 디버그 와이어만 보려면 그 옵션을 끄면 됩니다.",
            MessageType.Info);

        EditorGUILayout.PropertyField(serializedObject.FindProperty("enableCollisionDebugMode"), new GUIContent("Enable Collision Debug Mode"));
        bool debugEnabled = serializedObject.FindProperty("enableCollisionDebugMode").boolValue;

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("그룹 표시", EditorStyles.boldLabel);
        EditorGUI.BeginDisabledGroup(!debugEnabled);
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showCyanPca"), new GUIContent("Show CyanPca"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showGreenNeighbor"), new GUIContent("Show GreenNeighbor"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showOrangeFallback"), new GUIContent("Show OrangeFallback"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showOnlyLastHitCollider"), new GUIContent("Show Only Last Hit Collider"));
        if (serializedObject.FindProperty("showOnlyLastHitCollider").boolValue)
            EditorGUILayout.HelpBox("Show Only Last Hit Collider가 켜져 있으면 그룹 와이어는 그리지 않습니다.", MessageType.None);
        EditorGUI.EndDisabledGroup();

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("충돌 추적", EditorStyles.boldLabel);
        EditorGUI.BeginDisabledGroup(!debugEnabled);
        EditorGUILayout.PropertyField(serializedObject.FindProperty("targetRigidbody"), new GUIContent("Target Rigidbody"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("logCollisionDiagnostics"), new GUIContent("Log Collision Diagnostics"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showInGameView"), new GUIContent("Show In Game View"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("highlightSeconds"), new GUIContent("Highlight Seconds"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("keepHitCollidersVisible"), new GUIContent("Keep Hit Colliders Visible"));
        if (GUILayout.Button("Clear Hit Collider History"))
        {
            serializedObject.ApplyModifiedProperties();
            for (int i = 0; i < targets.Length; i++)
            {
                CollisionDebugMode debugMode = targets[i] as CollisionDebugMode;
                if (debugMode != null)
                    debugMode.ClearHitColliderHistory();
            }
        }
        EditorGUILayout.PropertyField(serializedObject.FindProperty("isolateCurrentContact"), new GUIContent("Isolate Current Contact"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("isolateContactIndex"), new GUIContent("Isolate Contact Index"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("debugPause"), new GUIContent("Debug Pause"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("physicsObject"));
        EditorGUILayout.HelpBox(
            "Target Rigidbody에는 씬에 있는 Rigidbody 인스턴스를 넣습니다. Prefab Asset이면 자동 추적으로 바꿉니다. 비어 있으면 Play 이후 Instantiate된 발사체를 포함해 추적합니다. Voxel BoxCollider에는 Relay를 붙이지 않습니다. Log Collision Diagnostics는 Enter마다 한 번만 출력합니다.",
            MessageType.None);
        EditorGUI.EndDisabledGroup();

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Voxel Collision Debug", EditorStyles.boldLabel);
        EditorGUI.BeginDisabledGroup(!debugEnabled);
        EditorGUILayout.PropertyField(serializedObject.FindProperty("enableVoxelCollisionDebug"), new GUIContent("Enable Voxel Collision Debug"));
        EditorGUI.BeginDisabledGroup(!serializedObject.FindProperty("enableVoxelCollisionDebug").boolValue);
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showSelectedEditableCollider"), new GUIContent("Show Selected Editable Collider"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showIndividualCollisionHighlight"), new GUIContent("Show Individual Collision Highlight"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showVoxelContactPoints"), new GUIContent("Show Contact Points"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showVoxelCollisionNormals"), new GUIContent("Show Collision Normals"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showVoxelColliderInformation"), new GUIContent("Show Collider Information"));
        EditorGUILayout.HelpBox(
            "Editable은 현재 선택한 Merged BoxCollider만 현재 Transform, Center, Size로 그립니다. Individual은 충돌한 복셀만 표시합니다. 선택 전용 표시는 선택을 해제하면 사라집니다.",
            MessageType.None);
        EditorGUI.EndDisabledGroup();
        EditorGUI.EndDisabledGroup();

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("실험", EditorStyles.boldLabel);
        EditorGUI.BeginDisabledGroup(!debugEnabled);
        EditorGUILayout.PropertyField(
            serializedObject.FindProperty("disableOrangeFallbackPhysics"),
            new GUIContent("Disable OrangeFallback Physics (Experimental)"));
        EditorGUILayout.HelpBox(
            "Play Mode에서만 OrangeFallback 자식 BoxCollider.enabled를 끄고, 해제하거나 Debug Mode를 끄면 실험 전 값으로 되돌립니다.",
            MessageType.None);
        EditorGUI.EndDisabledGroup();

        serializedObject.ApplyModifiedProperties();

        CollisionDebugMode mode = (CollisionDebugMode)target;
        if (!debugEnabled || !mode.HasHit)
            return;

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("마지막 충돌", EditorStyles.boldLabel);
        string record = mode.HitLabel;
        if (mode.TryDescribeVoxel(mode.HitCollider, out string voxelText))
            record += voxelText;
        EditorGUILayout.LabelField("기록", record, EditorStyles.wordWrappedLabel);
    }

    void OnEnable()
    {
        EditorApplication.update += RepaintWhileDebugging;
    }

    void OnDisable()
    {
        EditorApplication.update -= RepaintWhileDebugging;
    }

    void RepaintWhileDebugging()
    {
        CollisionDebugMode mode = target as CollisionDebugMode;
        if (mode != null && mode.enableCollisionDebugMode && Application.isPlaying)
            Repaint();
    }
}
