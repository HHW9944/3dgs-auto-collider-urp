using System.Collections.Generic;
using GsPhysicsToolkit.Physics;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Serialization;

[DisallowMultipleComponent]
[DefaultExecutionOrder(-2000)]
[AddComponentMenu("3DGS/Collision Debug Mode")]
public partial class CollisionDebugMode : MonoBehaviour
{
    const string CyanName = "CyanPca";
    const string GreenName = "GreenNeighbor";
    const string OrangeName = "OrangeFallback";

    static readonly Color CyanColor = new Color(0.1f, 0.85f, 1f, 0.95f);
    static readonly Color GreenColor = new Color(0.15f, 0.95f, 0.35f, 0.95f);
    static readonly Color OrangeColor = new Color(1f, 0.55f, 0.1f, 0.85f);
    static readonly Color HighlightColor = new Color(1f, 0.92f, 0.16f, 1f);
    static readonly Color ContactColor = new Color(1f, 0.2f, 0.15f, 1f);

    [Tooltip("켜야 충돌 추적, 디버그 와이어, 로그, OrangeFallback 실험이 동작합니다.")]
    public bool enableCollisionDebugMode;

    [Tooltip("Scene 뷰에 CyanPca 와이어를 그립니다. Collider.enabled는 바꾸지 않습니다.")]
    public bool showCyanPca;

    [Tooltip("Scene 뷰에 GreenNeighbor 와이어를 그립니다. Collider.enabled는 바꾸지 않습니다.")]
    public bool showGreenNeighbor;

    [Tooltip("Scene 뷰에 OrangeFallback 와이어를 그립니다. Collider.enabled는 바꾸지 않습니다.")]
    public bool showOrangeFallback;

    [Tooltip("그룹 와이어를 그리지 않고 마지막 충돌 Collider만 표시합니다.")]
    public bool showOnlyLastHitCollider = true;

    [Tooltip("Game 뷰에 마지막 충돌 와이어를 추가로 표시합니다. 3DGS 렌더러 설정은 바꾸지 않습니다.")]
    public bool showInGameView;

    [Min(0f)]
    [Tooltip("추적 대상이 박스에서 떠난 뒤 마지막 충돌 박스를 유지하는 시간(초)입니다. Keep Hit Colliders Visible이 켜져 있으면 이 시간과 관계없이 기록이 남습니다.")]
    public float highlightSeconds = 10f;

    [Tooltip("충돌했던 BoxCollider의 모서리와 접촉 면을 추적 대상이 떠난 뒤에도 유지합니다.")]
    public bool keepHitCollidersVisible;

    [Tooltip("추적할 Rigidbody입니다. 비어 있으면 Play 중에 나타난 Rigidbody를 자동으로 추적합니다.")]
    [FormerlySerializedAs("ball")]
    public Rigidbody targetRigidbody;

    [Tooltip("Relay 연결과, 기록하지 않은 충돌의 이유를 한 번씩만 출력합니다. Stay마다 반복하지 않습니다.")]
    public bool logCollisionDiagnostics;

    public GaussianPhysicsObject physicsObject;

    [Tooltip("Play Mode에서 OrangeFallback의 BoxCollider.enabled만 잠시 끕니다. Debug Mode를 끄면 원래 값으로 되돌립니다.")]
    public bool disableOrangeFallbackPhysics;

    [Tooltip("현재 접촉 중인 Collider 하나만 보고, 그룹 와이어는 숨깁니다.")]
    public bool isolateCurrentContact;

    [Tooltip("동시에 여러 박스에 닿아 있을 때 단독 검사할 접촉 번호입니다.")]
    public int isolateContactIndex;

    [Tooltip("Play Mode에서 Time.timeScale만 0으로 멈춥니다. Rigidbody 설정은 바꾸지 않습니다.")]
    public bool debugPause;

    [Header("Voxel Collision Debug")]
    [Tooltip("Enable Collision Debug Mode가 켜져 있을 때만 적용됩니다. 끄면 복셀 상자도 기존 BoxCollider 디버그 표시를 그대로 사용합니다.")]
    public bool enableVoxelCollisionDebug = true;

    [Tooltip("Hierarchy나 Scene에서 선택한 Merged BoxCollider만 현재 Transform, Center, Size로 그립니다.")]
    public bool showSelectedEditableCollider = true;

    [Tooltip("충돌한 Individual BoxCollider의 와이어를 표시합니다. 충돌하지 않은 복셀은 그리지 않습니다.")]
    public bool showIndividualCollisionHighlight = true;

    [Tooltip("Voxel Collision 상자의 접촉 점을 표시합니다. 다른 모드의 접촉 점은 바꾸지 않습니다.")]
    public bool showVoxelContactPoints = true;

    [Tooltip("Voxel Collision 상자의 충돌 법선을 표시합니다. 다른 모드의 법선은 바꾸지 않습니다.")]
    public bool showVoxelCollisionNormals = true;

    [Tooltip("Voxel Collision 상자의 이름, 종류, 현재 월드 좌표를 표시합니다. Individual은 저장된 복셀 인덱스도 표시합니다.")]
    public bool showVoxelColliderInformation = true;

    [System.NonSerialized] bool debugActive;
    [System.NonSerialized] bool experimentApplied;
    [System.NonSerialized] BoxCollider hitCollider;
    [System.NonSerialized] string hitObjectName;
    [System.NonSerialized] string hitKindName;
    [System.NonSerialized] string hitLabel;
    [System.NonSerialized] ColliderBuildKind hitKind;
    [System.NonSerialized] bool hitKindKnown;
    [System.NonSerialized] Vector3 hitPoint;
    [System.NonSerialized] Vector3 hitNormal;
    [System.NonSerialized] float hitGameTime;
    [System.NonSerialized] float hitExpireTime;
    [System.NonSerialized] bool hitEnabled;
    [System.NonSerialized] bool hitIsTrigger;
    [System.NonSerialized] int hitLayer;
    [System.NonSerialized] string hitLayerName;
    [System.NonSerialized] Rigidbody boundTarget;
    [System.NonSerialized] bool warnedMissingOrange;
    [System.NonSerialized] bool loggedTrackedBody;
    [System.NonSerialized] bool loggedAutoTrack;
    [System.NonSerialized] bool warnedNonSceneTarget;
    [System.NonSerialized] bool warnedKinematic;
    [System.NonSerialized] bool contactsHooked;
    [System.NonSerialized] int enterLogFrame = -1;
    [System.NonSerialized] HashSet<int> diagnosticKeys;
    [System.NonSerialized] HashSet<int> enterLoggedIds;
    List<ResolvedContact> resolvedContacts = new List<ResolvedContact>(8);
    List<ContactReportState> contactReports;
    [System.NonSerialized] List<OrangeEnabledState> orangeStates;
    [System.NonSerialized] List<CollisionDebugRelay> relays;
    [System.NonSerialized] GameObject hitLineRoot;
    [System.NonSerialized] LineRenderer[] hitLines;
    [System.NonSerialized] Material hitLineMaterial;

    static readonly int[] HitEdges =
    {
        0, 1, 0, 2, 0, 4,
        1, 3, 1, 5, 2, 3,
        2, 6, 3, 7, 4, 5,
        4, 6, 5, 7, 6, 7
    };

    struct OrangeEnabledState
    {
        public BoxCollider collider;
        public bool wasEnabled;
    }

    public bool HasHit => hitCollider != null;
    public string HitLabel => hitLabel;
    public BoxCollider HitCollider => hitCollider;
    public Vector3 HitPoint => hitPoint;
    public bool IsHighlightFresh => hitCollider != null && Time.unscaledTime <= hitExpireTime;

    public bool TryDescribeVoxel(BoxCollider box, out string text)
    {
        text = null;
        if (!enableCollisionDebugMode || !enableVoxelCollisionDebug || !showVoxelColliderInformation || box == null)
            return false;

        VoxelBoxPart part = box.GetComponent<VoxelBoxPart>();
        if (part == null)
            return false;

        Vector3 world = box.transform.TransformPoint(box.center);
        text = "\nworld " + world.ToString("F3");
        if (part.individual)
            text += "\nvoxel " + part.minX + ", " + part.minY + ", " + part.minZ;
        return true;
    }

    struct VoxelDrawPolicy
    {
        public bool voxel;
        public bool body;
        public bool point;
        public bool normal;
    }

    VoxelDrawPolicy PolicyFor(BoxCollider box)
    {
        VoxelDrawPolicy policy = new VoxelDrawPolicy { body = true, point = true, normal = true };
        if (!enableVoxelCollisionDebug || box == null)
            return policy;

        VoxelBoxPart part = box.GetComponent<VoxelBoxPart>();
        if (part == null)
            return policy;

        policy.voxel = true;
        if (part.individual && !showIndividualCollisionHighlight)
            policy.body = false;
        policy.point = showVoxelContactPoints;
        policy.normal = showVoxelCollisionNormals;
        return policy;
    }

    public bool ShouldDrawHit
    {
        get
        {
            return enableCollisionDebugMode && hitCollider != null && Time.unscaledTime <= hitExpireTime;
        }
    }

    void OnEnable()
    {
        if (!Application.isPlaying || !enableCollisionDebugMode)
            return;

        if (!debugActive)
            ActivateDebug();
        if (disableOrangeFallbackPhysics && !experimentApplied)
            ApplyOrangeExperiment();
    }

    void Update()
    {
        if (!enableCollisionDebugMode)
        {
            if (debugActive)
                DeactivateDebug();
            return;
        }

        if (!Application.isPlaying)
            return;

        if (!debugActive)
            ActivateDebug();

        if (disableOrangeFallbackPhysics != experimentApplied)
        {
            if (disableOrangeFallbackPhysics)
                ApplyOrangeExperiment();
            else
                RestoreOrange();
        }

        if (hitObjectName != null && hitCollider == null)
            ClearHitRecord();

        RefreshTracking();
        ApplyDebugPause();

        if (showInGameView && ShouldDrawHit && !keepHitCollidersVisible && PolicyFor(hitCollider).body)
            DrawRuntimeWire(hitCollider, HighlightColor);
    }

    void FixedUpdate()
    {
        if (!enableCollisionDebugMode || !Application.isPlaying)
            return;

        RefreshTracking();
    }

    void LateUpdate()
    {
        if (!enableCollisionDebugMode || !Application.isPlaying)
        {
            HideHitLines();
            return;
        }

        RefreshTracking();
        UpdateHitLines();
        DrawGameContactMesh();
    }

    void OnDisable()
    {
        if (debugActive || experimentApplied)
            DeactivateDebug();
    }

    void OnDrawGizmos()
    {
        if (!enableCollisionDebugMode)
            return;

        Matrix4x4 previousMatrix = Gizmos.matrix;
        Color previousColor = Gizmos.color;
        DrawSceneGizmos();
        Gizmos.matrix = previousMatrix;
        Gizmos.color = previousColor;
    }

    public void NotifyCollidersRebuilt()
    {
        if (hitObjectName != null && hitCollider == null)
            ClearHitRecord();

        if (!Application.isPlaying || !enableCollisionDebugMode || !disableOrangeFallbackPhysics)
            return;

        ApplyOrangeExperiment();
    }

    public void ReportCollision(Collision collision)
    {
        if (!enableCollisionDebugMode || collision == null)
            return;

        if (CollectToolkitContacts(collision) == 0)
            return;

        int best = 0;
        float bestSeparation = resolvedContacts[0].contact.separation;
        for (int i = 1; i < resolvedContacts.Count; i++)
        {
            float separation = resolvedContacts[i].contact.separation;
            if (separation < bestSeparation)
            {
                best = i;
                bestSeparation = separation;
            }
        }

        ResolvedContact chosen = resolvedContacts[best];
        RecordHit(chosen.box, chosen.point, chosen.normal);
    }

    void ActivateDebug()
    {
        debugActive = true;
        boundTarget = null;
        HookContacts();
        RefreshTracking();
        Debug.Log(
            "[CollisionDebug] 활성화. Target "
            + (UsableTarget() != null ? UsableTarget().name : targetRigidbody != null ? targetRigidbody.name + " (씬 인스턴스 아님, 자동 추적)" : "자동 추적")
            + ", ContactEvent 구독=" + contactsHooked
            + ", Show In Game View=" + showInGameView,
            this);
    }

    void DeactivateDebug()
    {
        UnhookContacts();
        RestoreOrange();
        RemoveRelays();
        DestroyHitLines();
        ClearLiveContacts();
        ClearHitColliderHistory();
        ReleaseDebugPause();
        debugActive = false;
        boundTarget = null;
        warnedMissingOrange = false;
        loggedTrackedBody = false;
        loggedAutoTrack = false;
        warnedNonSceneTarget = false;
        warnedKinematic = false;
        if (diagnosticKeys != null)
            diagnosticKeys.Clear();
        if (enterLoggedIds != null)
            enterLoggedIds.Clear();
    }

    void HookContacts()
    {
        if (contactsHooked)
            return;
        Physics.ContactEvent += OnPhysicsContacts;
        contactsHooked = true;
    }

    void UnhookContacts()
    {
        if (!contactsHooked)
            return;
        Physics.ContactEvent -= OnPhysicsContacts;
        contactsHooked = false;
        RestoreContactReports();
    }

    void OnPhysicsContacts(PhysicsScene scene, NativeArray<ContactPairHeader>.ReadOnly headers)
    {
        if (!enableCollisionDebugMode || !Application.isPlaying)
            return;

        for (int i = 0; i < headers.Length; i++)
        {
            ContactPairHeader header = headers[i];
            Rigidbody bodyA = header.body as Rigidbody;
            Rigidbody bodyB = header.otherBody as Rigidbody;
            if (!TracksBody(bodyA) && !TracksBody(bodyB))
                continue;

            int pairCount = header.pairCount;
            for (int pairIndex = 0; pairIndex < pairCount; pairIndex++)
            {
                ContactPair pair = header.GetContactPair(pairIndex);
                HandleContactPair(bodyA, bodyB, pair);
            }
        }
    }

    bool TracksBody(Rigidbody body)
    {
        if (body == null || IsEnvironmentPiece(body))
            return false;
        Rigidbody target = UsableTarget();
        if (target != null)
            return body == target;
        return true;
    }

    void HandleContactPair(Rigidbody bodyA, Rigidbody bodyB, ContactPair pair)
    {
        Collider first = pair.collider;
        Collider second = pair.otherCollider;
        if ((first != null && first.isTrigger) || (second != null && second.isTrigger))
            return;

        BoxCollider box = FindToolkitBox(first);
        Collider counterpart = second;
        Rigidbody hitter = bodyB;
        if (box == null)
        {
            box = FindToolkitBox(second);
            counterpart = first;
            hitter = bodyA;
        }

        if (box == null)
            return;

        if (hitter == null || IsEnvironmentPiece(hitter))
            hitter = TracksBody(bodyA) ? bodyA : bodyB;

        if (pair.isCollisionExit)
        {
            EndContactsForBody(hitter);
            return;
        }

        Vector3 point = box.transform.TransformPoint(box.center);
        Vector3 normal = Vector3.up;
        if (pair.contactCount > 0)
        {
            ContactPairPoint best = pair.GetContactPoint(0);
            for (int i = 1; i < pair.contactCount; i++)
            {
                ContactPairPoint candidate = pair.GetContactPoint(i);
                if (candidate.separation < best.separation)
                    best = candidate;
            }

            point = best.position;
            normal = best.normal.sqrMagnitude > 1e-8f ? best.normal.normalized : Vector3.up;
            Vector3 towardOther = counterpart != null ? counterpart.bounds.center - point : normal;
            if (towardOther.sqrMagnitude > 1e-8f && Vector3.Dot(normal, towardOther) < 0f)
                normal = -normal;
        }

        RecordHit(box, point, normal);
        UpsertLiveRaw(hitter, box, point, normal, counterpart);
        if (pair.isCollisionEnter)
            LogCollisionEnter(hitter, box, counterpart, point, normal, "ContactEvent", true, "기록 성공");
    }

    Rigidbody UsableTarget()
    {
        if (targetRigidbody == null)
            return null;
        if (!targetRigidbody.gameObject.scene.IsValid() || !targetRigidbody.gameObject.scene.isLoaded)
            return null;
        return targetRigidbody;
    }

    void RefreshTracking()
    {
        if (!Application.isPlaying || !enableCollisionDebugMode)
            return;

        Rigidbody target = UsableTarget();
        if (target != null)
        {
            if (target != boundTarget)
            {
                RemoveRelays();
                loggedTrackedBody = false;
                boundTarget = target;
            }

            TrackBody(target);
            return;
        }

        if (targetRigidbody != null && !warnedNonSceneTarget)
        {
            warnedNonSceneTarget = true;
            Debug.LogWarning(
                "[CollisionDebug] Target Rigidbody가 씬 인스턴스가 아닙니다. 런타임에 나타난 Rigidbody를 자동 추적합니다: " + targetRigidbody.name,
                targetRigidbody);
        }

        boundTarget = null;
        AttachSpawnedRigidbodies();
    }

    void AttachSpawnedRigidbodies()
    {
        if (!loggedAutoTrack)
        {
            loggedAutoTrack = true;
            Debug.Log("[CollisionDebug] Target Rigidbody가 비어 있어 씬의 Rigidbody를 자동 추적합니다.");
        }

        Rigidbody[] bodies = FindObjectsByType<Rigidbody>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        for (int i = 0; i < bodies.Length; i++)
        {
            Rigidbody body = bodies[i];
            if (body == null || IsEnvironmentPiece(body))
                continue;
            TrackBody(body);
        }
    }

    void TrackBody(Rigidbody body)
    {
        EnsureRelay(body);
        if (body == null || IsAncestorOfGenerated(body))
            return;

        Collider[] colliders = body.GetComponentsInChildren<Collider>(false);
        for (int i = 0; i < colliders.Length; i++)
        {
            Collider collider = colliders[i];
            if (collider == null || collider.gameObject == body.gameObject || IsEnvironmentCollider(collider))
                continue;
            EnsureRelayOn(collider.gameObject, body);
            RememberContactReport(collider);
        }

        Collider[] own = body.GetComponents<Collider>();
        for (int i = 0; i < own.Length; i++)
            RememberContactReport(own[i]);
    }

    bool IsAncestorOfGenerated(Rigidbody body)
    {
        Transform root = ResolveGeneratedRoot();
        return body != null && root != null && root.IsChildOf(body.transform);
    }

    static bool IsEnvironmentCollider(Collider collider)
    {
        if (collider == null)
            return false;
        return collider.GetComponent<VoxelBoxPart>() != null
            || collider.GetComponent<VoxelColliderPart>() != null
            || collider.GetComponent<ColliderShapeMarker>() != null;
    }

    void RememberContactReport(Collider collider)
    {
        if (collider == null || collider.providesContacts)
            return;
        if (contactReports == null)
            contactReports = new List<ContactReportState>(4);
        for (int i = 0; i < contactReports.Count; i++)
        {
            if (contactReports[i].collider == collider)
                return;
        }

        contactReports.Add(new ContactReportState { collider = collider, wasProviding = false });
        collider.providesContacts = true;
    }

    void RestoreContactReports()
    {
        if (contactReports == null)
            return;
        for (int i = 0; i < contactReports.Count; i++)
        {
            Collider collider = contactReports[i].collider;
            if (collider != null)
                collider.providesContacts = contactReports[i].wasProviding;
        }

        contactReports.Clear();
    }

    static bool IsEnvironmentPiece(Rigidbody body)
    {
        return body.GetComponent<VoxelBoxPart>() != null
            || body.GetComponent<VoxelColliderPart>() != null
            || body.GetComponent<ColliderShapeMarker>() != null;
    }

    void EnsureRelay(Rigidbody body)
    {
        if (body == null)
            return;

        if (!body.gameObject.scene.IsValid())
        {
            if (!warnedNonSceneTarget)
            {
                warnedNonSceneTarget = true;
                Debug.LogWarning("[CollisionDebug] Target Rigidbody가 씬 인스턴스가 아닙니다. 충돌 이벤트를 받지 못합니다: " + body.name, body);
            }
            return;
        }

        if (body.isKinematic && !warnedKinematic)
        {
            warnedKinematic = true;
            Debug.LogWarning("[CollisionDebug] 추적 Rigidbody가 Kinematic입니다. 정적 Collider와는 OnCollisionEnter가 오지 않을 수 있습니다: " + body.name, body);
        }

        EnsureRelayOn(body.gameObject, body);
    }

    void EnsureRelayOn(GameObject host, Rigidbody body)
    {
        if (host == null)
            return;

        CollisionDebugRelay relay = host.GetComponent<CollisionDebugRelay>();
        bool created = relay == null;
        if (relay == null)
            relay = host.AddComponent<CollisionDebugRelay>();
        relay.Bind(this);
        if (relays == null)
            relays = new List<CollisionDebugRelay>();
        if (!relays.Contains(relay))
            relays.Add(relay);

        if (targetRigidbody != null && !loggedTrackedBody)
        {
            loggedTrackedBody = true;
            Debug.Log("[CollisionDebug] Target Rigidbody를 추적합니다: " + body.name, body);
        }
        else if (created && logCollisionDiagnostics)
        {
            Debug.Log("[CollisionDebug] Relay를 연결했습니다: " + body.name, body);
        }
    }

    bool HasLiveRelay()
    {
        if (targetRigidbody == null || relays == null)
            return false;
        CollisionDebugRelay relay = targetRigidbody.GetComponent<CollisionDebugRelay>();
        return relay != null && relays.Contains(relay);
    }

    void RemoveRelays()
    {
        if (relays == null)
            return;

        for (int i = relays.Count - 1; i >= 0; i--)
        {
            CollisionDebugRelay relay = relays[i];
            if (relay != null)
            {
                if (Application.isPlaying)
                    Destroy(relay);
                else
                    DestroyImmediate(relay);
            }
        }

        relays.Clear();
    }

    void RecordHit(BoxCollider box, Vector3 point, Vector3 normal)
    {
        ColliderShapeMarker marker = box.GetComponent<ColliderShapeMarker>();
        hitCollider = box;
        hitObjectName = box.gameObject.name;
        hitPoint = point;
        hitNormal = normal.sqrMagnitude > 1e-8f ? normal.normalized : Vector3.up;
        hitGameTime = Time.time;
        hitExpireTime = Time.unscaledTime + Mathf.Max(0f, highlightSeconds);
        hitEnabled = box.enabled;
        hitIsTrigger = box.isTrigger;
        hitLayer = box.gameObject.layer;
        hitLayerName = LayerMask.LayerToName(hitLayer);
        if (string.IsNullOrEmpty(hitLayerName))
            hitLayerName = "Unnamed";

        if (marker != null)
        {
            hitKind = marker.kind;
            hitKindKnown = true;
            hitKindName = KindName(marker.kind);
        }
        else
        {
            hitKindKnown = false;
            hitKindName = ParentKindName(box.transform);
        }

        hitLabel = hitObjectName
            + "\n" + hitKindName
            + "\npoint " + hitPoint.ToString("F3")
            + "   t " + hitGameTime.ToString("F2") + "s"
            + "\nenabled " + hitEnabled
            + "   isTrigger " + hitIsTrigger
            + "   layer " + hitLayer + " (" + hitLayerName + ")";
    }

    void ClearHitRecord()
    {
        hitCollider = null;
        hitObjectName = null;
        hitKindName = null;
        hitLabel = null;
        hitKindKnown = false;
        hitExpireTime = 0f;
        hitNormal = Vector3.zero;
    }

    void ApplyOrangeExperiment()
    {
        RestoreOrange();
        experimentApplied = true;

        Transform group = FindGroup(OrangeName);
        if (group == null)
        {
            if (!warnedMissingOrange)
            {
                warnedMissingOrange = true;
                Debug.LogWarning("[CollisionDebug] OrangeFallback 그룹이 없습니다. Surface 모드로 생성한 Collider에서만 이 실험을 할 수 있습니다.");
            }
            return;
        }

        if (orangeStates == null)
            orangeStates = new List<OrangeEnabledState>();

        for (int i = 0; i < group.childCount; i++)
        {
            BoxCollider box = group.GetChild(i).GetComponent<BoxCollider>();
            if (box == null)
                continue;

            orangeStates.Add(new OrangeEnabledState { collider = box, wasEnabled = box.enabled });
            box.enabled = false;
        }
    }

    void RestoreOrange()
    {
        if (orangeStates != null)
        {
            for (int i = 0; i < orangeStates.Count; i++)
            {
                BoxCollider box = orangeStates[i].collider;
                if (box != null)
                    box.enabled = orangeStates[i].wasEnabled;
            }

            orangeStates.Clear();
        }

        experimentApplied = false;
    }

    void DrawSceneGizmos()
    {
        if (keepHitCollidersVisible)
            DrawKeptHitGizmos();

        if (isolateCurrentContact && LiveContactCount > 0)
        {
            DrawIsolatedContactGizmo();
            return;
        }

        if (!showOnlyLastHitCollider)
        {
            if (showCyanPca)
                DrawGroup(CyanName, CyanColor);
            if (showGreenNeighbor)
                DrawGroup(GreenName, GreenColor);
            if (showOrangeFallback)
                DrawGroup(OrangeName, OrangeColor);
        }

        DrawLiveContactGizmos();

        if (keepHitCollidersVisible && ShouldDrawHit && !IsLiveContact(hitCollider))
            DrawStoredVoxelContact(PolicyFor(hitCollider), true);

        if (keepHitCollidersVisible || !ShouldDrawHit || IsLiveContact(hitCollider))
            return;

        VoxelDrawPolicy policy = PolicyFor(hitCollider);
        if (policy.body)
        {
            Gizmos.color = HighlightColor;
            DrawWire(hitCollider);
        }

        if (!IsHighlightFresh)
            return;

        Gizmos.matrix = Matrix4x4.identity;
        float radius = Mathf.Max(hitCollider.size.magnitude * 0.08f, 0.05f);
        if (policy.point)
        {
            Gizmos.color = ContactColor;
            Gizmos.DrawLine(hitPoint - Vector3.right * radius, hitPoint + Vector3.right * radius);
            Gizmos.DrawLine(hitPoint - Vector3.up * radius, hitPoint + Vector3.up * radius);
            Gizmos.DrawLine(hitPoint - Vector3.forward * radius, hitPoint + Vector3.forward * radius);
        }

        DrawStoredVoxelContact(policy, false);
    }

    void DrawStoredVoxelContact(VoxelDrawPolicy policy, bool drawPoint)
    {
        if (!policy.voxel || hitCollider == null || !IsHighlightFresh)
            return;

        Gizmos.matrix = Matrix4x4.identity;
        float radius = Mathf.Max(hitCollider.size.magnitude * 0.08f, 0.05f);
        if (drawPoint && policy.point)
        {
            Gizmos.color = ContactColor;
            Gizmos.DrawLine(hitPoint - Vector3.right * radius, hitPoint + Vector3.right * radius);
            Gizmos.DrawLine(hitPoint - Vector3.up * radius, hitPoint + Vector3.up * radius);
            Gizmos.DrawLine(hitPoint - Vector3.forward * radius, hitPoint + Vector3.forward * radius);
        }

        if (!policy.normal || hitNormal.sqrMagnitude <= 1e-8f)
            return;

        Gizmos.color = NormalColor;
        Vector3 arrowEnd = hitPoint + hitNormal * Mathf.Max(radius * 4f, 0.25f);
        Gizmos.DrawLine(hitPoint, arrowEnd);
        Gizmos.DrawSphere(arrowEnd, radius * 0.65f);
    }

    void DrawGroup(string groupName, Color color)
    {
        Transform group = FindGroup(groupName);
        if (group == null)
            return;

        Gizmos.color = color;
        for (int i = 0; i < group.childCount; i++)
        {
            BoxCollider box = group.GetChild(i).GetComponent<BoxCollider>();
            if (box != null)
                DrawWire(box);
        }
    }

    static void DrawWire(BoxCollider box)
    {
        Gizmos.matrix = box.transform.localToWorldMatrix;
        Gizmos.DrawWireCube(box.center, box.size);
    }

    static void DrawRuntimeWire(BoxCollider box, Color color)
    {
        Transform target = box.transform;
        Vector3 center = box.center;
        Vector3 half = box.size * 0.5f;
        Vector3 p000 = target.TransformPoint(center + new Vector3(-half.x, -half.y, -half.z));
        Vector3 p001 = target.TransformPoint(center + new Vector3(-half.x, -half.y, half.z));
        Vector3 p010 = target.TransformPoint(center + new Vector3(-half.x, half.y, -half.z));
        Vector3 p011 = target.TransformPoint(center + new Vector3(-half.x, half.y, half.z));
        Vector3 p100 = target.TransformPoint(center + new Vector3(half.x, -half.y, -half.z));
        Vector3 p101 = target.TransformPoint(center + new Vector3(half.x, -half.y, half.z));
        Vector3 p110 = target.TransformPoint(center + new Vector3(half.x, half.y, -half.z));
        Vector3 p111 = target.TransformPoint(center + new Vector3(half.x, half.y, half.z));
        Debug.DrawLine(p000, p001, color);
        Debug.DrawLine(p001, p011, color);
        Debug.DrawLine(p011, p010, color);
        Debug.DrawLine(p010, p000, color);
        Debug.DrawLine(p100, p101, color);
        Debug.DrawLine(p101, p111, color);
        Debug.DrawLine(p111, p110, color);
        Debug.DrawLine(p110, p100, color);
        Debug.DrawLine(p000, p100, color);
        Debug.DrawLine(p001, p101, color);
        Debug.DrawLine(p010, p110, color);
        Debug.DrawLine(p011, p111, color);
    }

    void UpdateHitLines()
    {
        if (keepHitCollidersVisible || !showInGameView || !ShouldDrawHit || IsLiveContact(hitCollider) || !PolicyFor(hitCollider).body)
        {
            HideHitLines();
            return;
        }

        EnsureHitLines();
        if (hitLineRoot == null)
            return;

        hitLineRoot.SetActive(true);
        Vector3 center = hitCollider.center;
        Vector3 half = hitCollider.size * 0.5f;
        Transform target = hitCollider.transform;
        Vector3[] corners =
        {
            target.TransformPoint(center + new Vector3(-half.x, -half.y, -half.z)),
            target.TransformPoint(center + new Vector3(half.x, -half.y, -half.z)),
            target.TransformPoint(center + new Vector3(-half.x, half.y, -half.z)),
            target.TransformPoint(center + new Vector3(half.x, half.y, -half.z)),
            target.TransformPoint(center + new Vector3(-half.x, -half.y, half.z)),
            target.TransformPoint(center + new Vector3(half.x, -half.y, half.z)),
            target.TransformPoint(center + new Vector3(-half.x, half.y, half.z)),
            target.TransformPoint(center + new Vector3(half.x, half.y, half.z))
        };

        Color color = IsHighlightFresh ? HighlightColor : new Color(1f, 0.75f, 0.1f, 0.85f);
        if (hitLineMaterial != null)
            hitLineMaterial.SetColor("_Color", color);
        float width = Mathf.Max(hitCollider.size.magnitude * 0.035f, 0.12f);
        for (int edge = 0; edge < hitLines.Length; edge++)
        {
            LineRenderer line = hitLines[edge];
            line.startWidth = width;
            line.endWidth = width;
            line.startColor = color;
            line.endColor = color;
            line.SetPosition(0, corners[HitEdges[edge * 2]]);
            line.SetPosition(1, corners[HitEdges[edge * 2 + 1]]);
        }
    }

    void EnsureHitLines()
    {
        if (hitLineRoot != null)
            return;

        Shader shader = Shader.Find("Hidden/GsPhysicsToolkit/CollisionDebugWire");
        if (shader == null)
            shader = Shader.Find("Sprites/Default");
        if (shader == null)
            return;

        hitLineMaterial = new Material(shader);
        hitLineMaterial.hideFlags = HideFlags.HideAndDontSave;
        hitLineMaterial.renderQueue = 4001;
        hitLineRoot = new GameObject("CollisionDebugHitWire");
        hitLineRoot.hideFlags = HideFlags.HideAndDontSave;
        hitLines = new LineRenderer[12];
        for (int i = 0; i < hitLines.Length; i++)
        {
            GameObject edge = new GameObject("Edge");
            edge.hideFlags = HideFlags.HideAndDontSave;
            edge.transform.SetParent(hitLineRoot.transform, false);
            LineRenderer line = edge.AddComponent<LineRenderer>();
            line.positionCount = 2;
            line.useWorldSpace = true;
            line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            line.receiveShadows = false;
            line.sharedMaterial = hitLineMaterial;
            hitLines[i] = line;
        }
    }

    void HideHitLines()
    {
        if (hitLineRoot != null)
            hitLineRoot.SetActive(false);
    }

    void DestroyHitLines()
    {
        DestroyOwned(hitLineRoot);
        DestroyOwned(hitLineMaterial);
        hitLineRoot = null;
        hitLineMaterial = null;
        hitLines = null;
    }

    Transform FindGroup(string groupName)
    {
        Transform root = ResolveGeneratedRoot();
        if (root == null)
            return null;
        return root.Find(groupName);
    }

    Transform ResolveGeneratedRoot()
    {
        if (physicsObject == null)
            physicsObject = GetComponent<GaussianPhysicsObject>();
        if (physicsObject == null || physicsObject.generatedColliders == null)
            return null;
        return physicsObject.generatedColliders;
    }

    bool BelongsToToolkit(BoxCollider box)
    {
        if (box.GetComponent<VoxelBoxPart>() != null)
            return true;
        if (box.GetComponent<ColliderShapeMarker>() != null)
            return true;

        Transform root = ResolveGeneratedRoot();
        return root != null && box.transform.IsChildOf(root);
    }

    struct ResolvedContact
    {
        public BoxCollider box;
        public ContactPoint contact;
        public Vector3 point;
        public Vector3 normal;
        public bool hasContact;
    }

    struct ContactReportState
    {
        public Collider collider;
        public bool wasProviding;
    }

    int CollectToolkitContacts(Collision collision)
    {
        if (resolvedContacts == null)
            resolvedContacts = new List<ResolvedContact>(8);
        resolvedContacts.Clear();
        if (collision == null)
            return 0;

#if UNITY_6000_0_OR_NEWER
        Collider receiver = collision.thisCollider;
#else
        Collider receiver = null;
#endif
        ConsiderCollisionCollider(collision.collider, receiver, collision, false);
        ConsiderCollisionCollider(receiver, collision.collider, collision, true);
        ConsiderGameObject(collision.gameObject, receiver, collision, false);
#if UNITY_6000_0_OR_NEWER
        ConsiderGameObject(collision.thisGameObject, collision.collider, collision, true);
#endif

        for (int i = 0; i < collision.contactCount; i++)
        {
            ContactPoint candidate = collision.GetContact(i);
            if (!TryPickBox(candidate, out BoxCollider box, out bool callbackOnBox))
                continue;

            int existing = IndexOfResolved(box);
            ResolvedContact resolved = MakeResolved(box, candidate, callbackOnBox);
            if (existing < 0)
                resolvedContacts.Add(resolved);
            else if (!resolvedContacts[existing].hasContact || candidate.separation < resolvedContacts[existing].contact.separation)
                resolvedContacts[existing] = resolved;
        }

        return resolvedContacts.Count;
    }

    void ConsiderGameObject(GameObject go, Collider counterpart, Collision collision, bool callbackOnBox)
    {
        if (go == null)
            return;

        Collider collider = go.GetComponent<Collider>();
        if (collider == null)
        {
            VoxelBoxPart part = go.GetComponent<VoxelBoxPart>();
            if (part != null)
                collider = part.GetComponent<BoxCollider>();
        }

        ConsiderCollisionCollider(collider, counterpart, collision, callbackOnBox);
    }

    void ConsiderCollisionCollider(Collider candidate, Collider counterpart, Collision collision, bool callbackOnBox)
    {
        BoxCollider box = FindToolkitBox(candidate);
        if (box == null || IndexOfResolved(box) >= 0)
            return;

        Vector3 point = box.transform.TransformPoint(box.center);
        Vector3 normal = Vector3.up;
        bool hasContact = false;
        ContactPoint contact = default;
        for (int i = 0; i < collision.contactCount; i++)
        {
            ContactPoint candidatePoint = collision.GetContact(i);
            bool mentionsBox = candidatePoint.thisCollider == box || candidatePoint.otherCollider == box || collision.collider == box;
            if (!mentionsBox && collision.contactCount != 1)
                continue;
            if (!hasContact || candidatePoint.separation < contact.separation)
            {
                hasContact = true;
                contact = candidatePoint;
                point = candidatePoint.point;
                normal = candidatePoint.normal.sqrMagnitude > 1e-8f ? candidatePoint.normal.normalized : Vector3.up;
                if (callbackOnBox || candidatePoint.thisCollider == box)
                    normal = -normal;
            }
        }

        if (!hasContact)
        {
            Vector3 origin = counterpart != null ? counterpart.bounds.center : point;
            point = box.ClosestPoint(origin);
            Vector3 away = origin - point;
            normal = away.sqrMagnitude > 1e-8f ? away.normalized : Vector3.up;
        }

        resolvedContacts.Add(new ResolvedContact
        {
            box = box,
            contact = contact,
            point = point,
            normal = normal,
            hasContact = hasContact
        });
    }

    int IndexOfResolved(BoxCollider box)
    {
        for (int i = 0; i < resolvedContacts.Count; i++)
        {
            if (resolvedContacts[i].box == box)
                return i;
        }

        return -1;
    }

    bool TryPickBox(ContactPoint candidate, out BoxCollider box, out bool callbackOnBox)
    {
        BoxCollider own = FindToolkitBox(candidate.thisCollider);
        BoxCollider other = FindToolkitBox(candidate.otherCollider);
        if (own != null)
        {
            box = own;
            callbackOnBox = true;
            return true;
        }

        if (other != null)
        {
            box = other;
            callbackOnBox = false;
            return true;
        }

        box = null;
        callbackOnBox = false;
        return false;
    }

    BoxCollider FindToolkitBox(Collider collider)
    {
        if (collider == null)
            return null;

        VoxelBoxPart part = collider.GetComponent<VoxelBoxPart>();
        if (part == null)
            part = collider.GetComponentInParent<VoxelBoxPart>();

        BoxCollider box = part != null ? part.GetComponent<BoxCollider>() : collider as BoxCollider;
        if (box == null)
            box = collider.GetComponentInParent<BoxCollider>();
        if (box == null || !box.enabled || !box.gameObject.activeInHierarchy)
            return null;
        if (part == null && !BelongsToToolkit(box))
            return null;
        return box;
    }

    static ResolvedContact MakeResolved(BoxCollider box, ContactPoint candidate, bool callbackOnBox)
    {
        Vector3 normal = candidate.normal.sqrMagnitude > 1e-8f ? candidate.normal.normalized : Vector3.up;
        if (callbackOnBox)
            normal = -normal;
        return new ResolvedContact { box = box, contact = candidate, point = candidate.point, normal = normal, hasContact = true };
    }

    public void HandleCollisionEnter(Rigidbody body, Collision collision)
    {
        ReportCollision(collision);
        NoteCollision(body, collision, false);
        bool recorded = resolvedContacts != null && resolvedContacts.Count > 0;
        string result = recorded
            ? "기록 성공. Scene 와이어는 Gizmo, Game View는 Show In Game View=" + showInGameView
            : "기록 실패: " + DescribeCollision(collision);
        LogCollisionEnter(body, collision, "Relay", recorded, result);
    }

    void LogCollisionEnter(Rigidbody body, Collision collision, string source, bool recorded, string result)
    {
        if (!logCollisionDiagnostics || collision == null)
            return;

#if UNITY_6000_0_OR_NEWER
        Collider receiver = collision.thisCollider;
#else
        Collider receiver = null;
#endif
        Collider struck = collision.collider;
        BoxCollider box = FindToolkitBox(struck);
        if (box == null)
            box = FindToolkitBox(receiver);
        if (box == null && resolvedContacts != null && resolvedContacts.Count > 0)
            box = resolvedContacts[0].box;

        int id = RuntimeId(box != null ? box : struck) ^ RuntimeId(body);
        if (enterLogFrame != Time.frameCount)
        {
            enterLogFrame = Time.frameCount;
            if (enterLoggedIds == null)
                enterLoggedIds = new HashSet<int>();
            enterLoggedIds.Clear();
        }
        else if (enterLoggedIds == null)
        {
            enterLoggedIds = new HashSet<int>();
        }

        if (!enterLoggedIds.Add(id))
            return;

        Vector3 point = hitPoint;
        Vector3 normal = hitNormal;
        if (collision.contactCount > 0)
        {
            ContactPoint contact = collision.GetContact(0);
            point = contact.point;
            normal = contact.normal;
        }

        VoxelBoxPart part = box != null ? box.GetComponent<VoxelBoxPart>() : null;
        Transform subject = box != null ? box.transform : struck != null ? struck.transform : null;
        Debug.Log(
            "[CollisionDebug] Collision Enter\n"
            + "Rigidbody: " + (body != null ? body.name : "(없음)") + "\n"
            + "충돌 Collider: " + ColliderLabel(struck) + "\n"
            + "수신 Collider: " + ColliderLabel(receiver) + "\n"
            + "부모: " + HierarchyOf(subject) + "\n"
            + "VoxelBoxPart: " + (part != null ? "있음, " + (part.individual ? "Individual" : "Merged") : "없음") + "\n"
            + "GeneratedColliders: " + (subject != null && IsUnderGenerated(subject) ? "예" : "아니오") + "\n"
            + "접촉점: " + point.ToString("F3") + "\n"
            + "법선: " + normal.ToString("F3") + "\n"
            + "출처: " + source + "\n"
            + result,
            box != null ? box : struck);
    }

    void LogCollisionEnter(Rigidbody body, BoxCollider box, Collider counterpart, Vector3 point, Vector3 normal, string source, bool recorded, string result)
    {
        if (!logCollisionDiagnostics)
            return;

        int id = RuntimeId(box) ^ RuntimeId(body);
        if (enterLogFrame != Time.frameCount)
        {
            enterLogFrame = Time.frameCount;
            if (enterLoggedIds == null)
                enterLoggedIds = new HashSet<int>();
            enterLoggedIds.Clear();
        }
        else if (enterLoggedIds == null)
        {
            enterLoggedIds = new HashSet<int>();
        }

        if (!enterLoggedIds.Add(id))
            return;

        VoxelBoxPart part = box != null ? box.GetComponent<VoxelBoxPart>() : null;
        Transform subject = box != null ? box.transform : null;
        Debug.Log(
            "[CollisionDebug] Collision Enter\n"
            + "Rigidbody: " + (body != null ? body.name : "(없음)") + "\n"
            + "충돌 Collider: " + ColliderLabel(box) + "\n"
            + "상대 Collider: " + ColliderLabel(counterpart) + "\n"
            + "부모: " + HierarchyOf(subject) + "\n"
            + "VoxelBoxPart: " + (part != null ? "있음, " + (part.individual ? "Individual" : "Merged") : "없음") + "\n"
            + "GeneratedColliders: " + (subject != null && IsUnderGenerated(subject) ? "예" : "아니오") + "\n"
            + "접촉점: " + point.ToString("F3") + "\n"
            + "법선: " + normal.ToString("F3") + "\n"
            + "출처: " + source + "\n"
            + result,
            box);
    }

    string DescribeCollision(Collision collision)
    {
        if (collision == null)
            return "Collision이 없습니다.";
#if UNITY_6000_0_OR_NEWER
        string receiver = DescribeReject(collision.thisCollider);
#else
        string receiver = "수신 Collider를 이 Unity 버전에서 읽지 못했습니다.";
#endif
        return "충돌 Collider " + DescribeReject(collision.collider) + " / 수신 Collider " + receiver;
    }

    static string ColliderLabel(Collider collider)
    {
        if (collider == null)
            return "(없음)";
        return collider.name + " (" + collider.GetType().Name + ")";
    }

    bool IsUnderGenerated(Transform subject)
    {
        Transform root = ResolveGeneratedRoot();
        return root != null && subject != null && (subject == root || subject.IsChildOf(root));
    }

    static string HierarchyOf(Transform subject)
    {
        if (subject == null)
            return "(없음)";

        string path = subject.name;
        int guard = 0;
        Transform cursor = subject.parent;
        while (cursor != null && guard++ < 12)
        {
            path = cursor.name + "/" + path;
            cursor = cursor.parent;
        }

        return path;
    }

    void OnGUI()
    {
        if (!Application.isPlaying || !enableCollisionDebugMode || !showInGameView || hitCollider == null)
            return;
        if (!ShouldDrawHit && !IsLiveContact(hitCollider))
            return;
        if (!PolicyFor(hitCollider).body)
            return;

        Camera camera = Camera.main;
        if (camera == null && Camera.allCamerasCount > 0)
            camera = Camera.allCameras[0];
        if (camera == null)
            return;

        Vector3 screen = camera.WorldToScreenPoint(hitPoint);
        if (screen.z < 0f)
            return;

        string text = hitCollider.name;
        if (showVoxelColliderInformation && TryDescribeVoxel(hitCollider, out string voxelText))
            text += voxelText;
        else if (!string.IsNullOrEmpty(hitKindName))
            text += "\n" + hitKindName;

        float top = Screen.height - screen.y;
        GUI.Label(new Rect(screen.x + 12f, top - 16f, 460f, 96f), text);
    }

    void NoteRejected(Rigidbody body, Collision collision)
    {
        if (!logCollisionDiagnostics || collision == null)
            return;

        Collider other = collision.collider;
        int key = (RuntimeId(body) * 397) ^ RuntimeId(other);
        if (diagnosticKeys == null)
            diagnosticKeys = new HashSet<int>();
        if (!diagnosticKeys.Add(key))
            return;

        string otherName = other != null ? other.name + " (" + other.GetType().Name + ")" : "(없음)";
        Debug.Log(
            "[CollisionDebug] 충돌 이벤트는 들어왔지만 기록하지 않았습니다. 추적 "
            + (body != null ? body.name : "(없음)")
            + " / 상대 " + otherName
            + " / 접촉점 " + collision.contactCount + "개. "
            + DescribeReject(other),
            other);
    }

    string DescribeReject(Collider other)
    {
        if (other == null)
            return "상대 Collider가 없습니다.";
        if (!other.enabled || !other.gameObject.activeInHierarchy)
            return "상대 Collider가 비활성입니다.";
        if (FindToolkitBox(other) != null)
            return "툴킷 BoxCollider는 찾았지만 접촉 기록에 넣지 못했습니다.";
        if (other.GetComponentInParent<VoxelBoxPart>() == null && other.GetComponentInParent<ColliderShapeMarker>() == null)
            return "상대가 GeneratedColliders의 Voxel BoxCollider가 아닙니다. 종류=" + other.GetType().Name;
        return "상대 Collider에서 활성 BoxCollider를 찾지 못했습니다.";
    }

    static int RuntimeId(Object target)
    {
        if (target == null)
            return 0;
#if UNITY_6000_0_OR_NEWER
        return target.GetEntityId().GetHashCode();
#else
        return target.GetInstanceID();
#endif
    }

    static void DestroyOwned(Object owned)
    {
        if (owned == null || (owned.hideFlags & HideFlags.DontSave) == 0)
            return;

        if (Application.isPlaying)
            UnityEngine.Object.Destroy(owned);
        else
            UnityEngine.Object.DestroyImmediate(owned);
    }

    static string KindName(ColliderBuildKind kind)
    {
        switch (kind)
        {
            case ColliderBuildKind.Pca:
                return CyanName;
            case ColliderBuildKind.Neighbor:
                return GreenName;
            default:
                return OrangeName;
        }
    }

    static string ParentKindName(Transform boxTransform)
    {
        VoxelBoxPart voxel = boxTransform.GetComponent<VoxelBoxPart>();
        if (voxel != null)
            return voxel.individual ? "VoxelIndividual" : "VoxelMerged";

        Transform parent = boxTransform.parent;
        if (parent == null)
            return "Legacy";
        if (parent.name == CyanName || parent.name == GreenName || parent.name == OrangeName)
            return parent.name;
        return "Legacy";
    }
}
