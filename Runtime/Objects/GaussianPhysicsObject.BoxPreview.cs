using System.Collections.Generic;
using GsPhysicsToolkit.Physics;
using UnityEngine;

public partial class GaussianPhysicsObject
{
    const int VoxelBoxPreviewChunkSize = 128;
    const int VoxelBoxPreviewBoxesPerStep = 512;
    const int VoxelBoxPreviewLiveScanLimit = 4096;

    static readonly Vector3[] UnitCubeCorners =
    {
        new Vector3(-0.5f, -0.5f, -0.5f),
        new Vector3(0.5f, -0.5f, -0.5f),
        new Vector3(0.5f, 0.5f, -0.5f),
        new Vector3(-0.5f, 0.5f, -0.5f),
        new Vector3(-0.5f, -0.5f, 0.5f),
        new Vector3(0.5f, -0.5f, 0.5f),
        new Vector3(0.5f, 0.5f, 0.5f),
        new Vector3(-0.5f, 0.5f, 0.5f)
    };

    static readonly int[] UnitCubeFaceQuads =
    {
        0, 1, 2, 3,
        5, 4, 7, 6,
        4, 0, 3, 7,
        1, 5, 6, 2,
        4, 5, 1, 0,
        3, 2, 6, 7
    };

    static readonly int[] UnitCubeEdges =
    {
        0, 1, 1, 2, 2, 3, 3, 0,
        4, 5, 5, 6, 6, 7, 7, 4,
        0, 4, 1, 5, 2, 6, 3, 7
    };

    [System.NonSerialized] Material voxelBoxPreviewMaterial;
    [System.NonSerialized] List<Mesh> voxelBoxPreviewFaceMeshes;
    [System.NonSerialized] List<Mesh> voxelBoxPreviewEdgeMeshes;
    [System.NonSerialized] BoxCollider[] voxelBoxPreviewBoxes;
    [System.NonSerialized] Vector3[] voxelBoxPreviewCenters;
    [System.NonSerialized] Vector3[] voxelBoxPreviewSizes;
    [System.NonSerialized] Vector3[] voxelBoxPreviewPositions;
    [System.NonSerialized] Quaternion[] voxelBoxPreviewRotations;
    [System.NonSerialized] int voxelBoxPreviewBuilt;
    [System.NonSerialized] int voxelBoxPreviewCachedCount;
    [System.NonSerialized] string voxelBoxPreviewCachedId;
    [System.NonSerialized] Transform voxelBoxPreviewCachedParent;
    [System.NonSerialized] bool voxelBoxPreviewBuilding;

    readonly List<Vector3> voxelBoxFaceVertices = new List<Vector3>(VoxelBoxPreviewChunkSize * 24);
    readonly List<int> voxelBoxFaceIndices = new List<int>(VoxelBoxPreviewChunkSize * 36);
    readonly List<Vector3> voxelBoxEdgeVertices = new List<Vector3>(VoxelBoxPreviewChunkSize * 24);
    readonly List<int> voxelBoxEdgeIndices = new List<int>(VoxelBoxPreviewChunkSize * 24);

    public void InvalidateVoxelBoxPreview()
    {
        voxelBoxPreviewCachedId = null;
        voxelBoxPreviewBuilt = 0;
        voxelBoxPreviewBuilding = false;
        voxelBoxPreviewBoxes = null;
        ClearVoxelBoxPreviewMeshes();
    }

    void DrawVoxelBoxColliderPreview()
    {
        if (colliderMode != ColliderGenerationMode.VoxelCollision || !showVoxelColliderPreview || generatedColliders == null)
        {
            ReleaseVoxelBoxPreview();
            return;
        }

        if (!showVoxelColliderFaces && !showVoxelColliderEdges)
            return;

        if (!EnsureVoxelBoxPreview())
            return;

        if (voxelBoxPreviewMaterial == null)
        {
            Shader shader = Shader.Find("Hidden/GsPhysicsToolkit/VoxelBoxPreview");
            if (shader == null)
                return;
            voxelBoxPreviewMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        }

        Matrix4x4 matrix = generatedColliders.localToWorldMatrix;
        int chunks = voxelBoxPreviewFaceMeshes != null ? voxelBoxPreviewFaceMeshes.Count : 0;
        if (showVoxelColliderFaces && chunks > 0)
        {
            Color face = voxelColliderFaceColor;
            face.a = Mathf.Clamp01(voxelColliderFaceOpacity);
            voxelBoxPreviewMaterial.SetColor("_Color", face);
            voxelBoxPreviewMaterial.SetPass(0);
            for (int i = 0; i < chunks; i++)
            {
                Mesh mesh = voxelBoxPreviewFaceMeshes[i];
                if (mesh != null)
                    Graphics.DrawMeshNow(mesh, matrix);
            }
        }

        int edgeChunks = voxelBoxPreviewEdgeMeshes != null ? voxelBoxPreviewEdgeMeshes.Count : 0;
        if (showVoxelColliderEdges && edgeChunks > 0)
        {
            Color edge = voxelColliderEdgeColor;
            edge.a = 1f;
            voxelBoxPreviewMaterial.SetColor("_Color", edge);
            voxelBoxPreviewMaterial.SetPass(1);
            for (int i = 0; i < edgeChunks; i++)
            {
                Mesh mesh = voxelBoxPreviewEdgeMeshes[i];
                if (mesh != null)
                    Graphics.DrawMeshNow(mesh, matrix);
            }
        }

#if UNITY_EDITOR
        if (voxelBoxPreviewBuilding)
            UnityEditor.SceneView.RepaintAll();
#endif
    }

    bool EnsureVoxelBoxPreview()
    {
        if (CacheNeedsRebuild())
            BeginVoxelBoxPreviewRebuild();

        RefreshEditedVoxelBoxes();

        if (voxelBoxPreviewBuilding)
            BuildVoxelBoxPreviewStep();

        return voxelBoxPreviewFaceMeshes != null && voxelBoxPreviewFaceMeshes.Count > 0;
    }

    bool CacheNeedsRebuild()
    {
        if (voxelBoxPreviewBoxes == null || voxelBoxPreviewCachedParent != generatedColliders)
            return true;
        if (voxelBoxPreviewCachedId != (voxelBoxGenerationId ?? string.Empty))
            return true;
        return voxelBoxPreviewCachedCount != voxelBoxCreated;
    }

    void BeginVoxelBoxPreviewRebuild()
    {
        VoxelBoxPart[] parts = generatedColliders.GetComponentsInChildren<VoxelBoxPart>(true);
        int count = 0;
        if (parts != null)
        {
            for (int i = 0; i < parts.Length; i++)
            {
                if (IsPreviewableVoxelBox(parts[i]))
                    count++;
            }
        }

        voxelBoxPreviewBoxes = new BoxCollider[count];
        voxelBoxPreviewCenters = new Vector3[count];
        voxelBoxPreviewSizes = new Vector3[count];
        voxelBoxPreviewPositions = new Vector3[count];
        voxelBoxPreviewRotations = new Quaternion[count];
        int write = 0;
        if (parts != null)
        {
            for (int i = 0; i < parts.Length; i++)
            {
                if (!IsPreviewableVoxelBox(parts[i]))
                    continue;
                voxelBoxPreviewBoxes[write] = parts[i].GetComponent<BoxCollider>();
                write++;
            }
        }

        voxelBoxPreviewCachedId = voxelBoxGenerationId ?? string.Empty;
        voxelBoxPreviewCachedCount = voxelBoxCreated;
        voxelBoxPreviewCachedParent = generatedColliders;
        voxelBoxPreviewBuilt = 0;
        voxelBoxPreviewBuilding = count > 0;
        ClearVoxelBoxPreviewMeshes();
        if (voxelBoxPreviewFaceMeshes == null)
            voxelBoxPreviewFaceMeshes = new List<Mesh>(Mathf.Max(1, count / VoxelBoxPreviewChunkSize + 1));
        if (voxelBoxPreviewEdgeMeshes == null)
            voxelBoxPreviewEdgeMeshes = new List<Mesh>(Mathf.Max(1, count / VoxelBoxPreviewChunkSize + 1));
    }

    static bool IsPreviewableVoxelBox(VoxelBoxPart part)
    {
        if (part == null)
            return false;
        BoxCollider box = part.GetComponent<BoxCollider>();
        return box != null && box.enabled && part.gameObject.activeInHierarchy;
    }

    void BuildVoxelBoxPreviewStep()
    {
        if (voxelBoxPreviewBoxes == null)
        {
            voxelBoxPreviewBuilding = false;
            return;
        }

        int limit = Mathf.Min(voxelBoxPreviewBoxes.Length, voxelBoxPreviewBuilt + VoxelBoxPreviewBoxesPerStep);
        int chunkStart = voxelBoxPreviewBuilt / VoxelBoxPreviewChunkSize * VoxelBoxPreviewChunkSize;
        while (voxelBoxPreviewBuilt < limit)
        {
            int nextChunkEnd = chunkStart + VoxelBoxPreviewChunkSize;
            int end = Mathf.Min(Mathf.Min(limit, nextChunkEnd), voxelBoxPreviewBoxes.Length);
            AppendVoxelBoxPreviewRange(chunkStart, end);
            if (end >= nextChunkEnd || end >= voxelBoxPreviewBoxes.Length)
            {
                FinishVoxelBoxPreviewChunk(chunkStart, end);
                chunkStart = end;
            }

            voxelBoxPreviewBuilt = end;
        }

        voxelBoxPreviewBuilding = voxelBoxPreviewBuilt < voxelBoxPreviewBoxes.Length;
    }

    void AppendVoxelBoxPreviewRange(int start, int end)
    {
        if (start % VoxelBoxPreviewChunkSize == 0)
        {
            voxelBoxFaceVertices.Clear();
            voxelBoxFaceIndices.Clear();
            voxelBoxEdgeVertices.Clear();
            voxelBoxEdgeIndices.Clear();
        }

        for (int i = start; i < end; i++)
            AddVoxelBoxPreviewGeometry(i);
    }

    void FinishVoxelBoxPreviewChunk(int start, int end)
    {
        if (end <= start)
            return;

        Mesh faces = CreateOwnedPreviewMesh("VoxelBoxPreviewFaces");
        faces.SetVertices(voxelBoxFaceVertices);
        faces.SetIndices(voxelBoxFaceIndices.ToArray(), MeshTopology.Triangles, 0, false);
        faces.RecalculateBounds();
        voxelBoxPreviewFaceMeshes.Add(faces);

        Mesh edges = CreateOwnedPreviewMesh("VoxelBoxPreviewEdges");
        edges.SetVertices(voxelBoxEdgeVertices);
        edges.SetIndices(voxelBoxEdgeIndices.ToArray(), MeshTopology.Lines, 0, false);
        edges.RecalculateBounds();
        voxelBoxPreviewEdgeMeshes.Add(edges);
    }

    void RebuildVoxelBoxPreviewChunk(int chunkIndex)
    {
        if (voxelBoxPreviewBoxes == null || voxelBoxPreviewFaceMeshes == null)
            return;

        int start = chunkIndex * VoxelBoxPreviewChunkSize;
        if (start >= voxelBoxPreviewBoxes.Length)
            return;

        int end = Mathf.Min(start + VoxelBoxPreviewChunkSize, voxelBoxPreviewBoxes.Length);
        voxelBoxFaceVertices.Clear();
        voxelBoxFaceIndices.Clear();
        voxelBoxEdgeVertices.Clear();
        voxelBoxEdgeIndices.Clear();
        for (int i = start; i < end; i++)
            AddVoxelBoxPreviewGeometry(i);

        Mesh faces = chunkIndex < voxelBoxPreviewFaceMeshes.Count
            ? voxelBoxPreviewFaceMeshes[chunkIndex]
            : CreateOwnedPreviewMesh("VoxelBoxPreviewFaces");
        faces.Clear();
        faces.SetVertices(voxelBoxFaceVertices);
        faces.SetIndices(voxelBoxFaceIndices.ToArray(), MeshTopology.Triangles, 0, false);
        faces.RecalculateBounds();
        if (chunkIndex >= voxelBoxPreviewFaceMeshes.Count)
            voxelBoxPreviewFaceMeshes.Add(faces);

        Mesh edges = chunkIndex < voxelBoxPreviewEdgeMeshes.Count
            ? voxelBoxPreviewEdgeMeshes[chunkIndex]
            : CreateOwnedPreviewMesh("VoxelBoxPreviewEdges");
        edges.Clear();
        edges.SetVertices(voxelBoxEdgeVertices);
        edges.SetIndices(voxelBoxEdgeIndices.ToArray(), MeshTopology.Lines, 0, false);
        edges.RecalculateBounds();
        if (chunkIndex >= voxelBoxPreviewEdgeMeshes.Count)
            voxelBoxPreviewEdgeMeshes.Add(edges);
    }

    void AddVoxelBoxPreviewGeometry(int index)
    {
        BoxCollider box = voxelBoxPreviewBoxes[index];
        if (box == null || generatedColliders == null)
            return;

        Matrix4x4 local = generatedColliders.worldToLocalMatrix
            * box.transform.localToWorldMatrix
            * Matrix4x4.TRS(box.center, Quaternion.identity, box.size);

        voxelBoxPreviewCenters[index] = box.center;
        voxelBoxPreviewSizes[index] = box.size;
        voxelBoxPreviewPositions[index] = box.transform.position;
        voxelBoxPreviewRotations[index] = box.transform.rotation;

        Vector3[] corners = new Vector3[8];
        for (int i = 0; i < 8; i++)
            corners[i] = local.MultiplyPoint3x4(UnitCubeCorners[i]);

        for (int face = 0; face < 6; face++)
        {
            int quad = face * 4;
            Vector3 a = corners[UnitCubeFaceQuads[quad]];
            Vector3 b = corners[UnitCubeFaceQuads[quad + 1]];
            Vector3 c = corners[UnitCubeFaceQuads[quad + 2]];
            Vector3 d = corners[UnitCubeFaceQuads[quad + 3]];
            int vert = voxelBoxFaceVertices.Count;
            voxelBoxFaceVertices.Add(a);
            voxelBoxFaceVertices.Add(b);
            voxelBoxFaceVertices.Add(c);
            voxelBoxFaceVertices.Add(d);
            voxelBoxFaceIndices.Add(vert);
            voxelBoxFaceIndices.Add(vert + 1);
            voxelBoxFaceIndices.Add(vert + 2);
            voxelBoxFaceIndices.Add(vert);
            voxelBoxFaceIndices.Add(vert + 2);
            voxelBoxFaceIndices.Add(vert + 3);
        }

        int edgeStart = voxelBoxEdgeVertices.Count;
        for (int i = 0; i < 8; i++)
            voxelBoxEdgeVertices.Add(corners[i]);
        for (int i = 0; i < UnitCubeEdges.Length; i++)
            voxelBoxEdgeIndices.Add(edgeStart + UnitCubeEdges[i]);
    }

    void RefreshEditedVoxelBoxes()
    {
        if (voxelBoxPreviewBuilding || voxelBoxPreviewBoxes == null || generatedColliders == null)
            return;

        bool rebuilt = false;
        int scan = Mathf.Min(voxelBoxPreviewBoxes.Length, VoxelBoxPreviewLiveScanLimit);
        if (voxelBoxPreviewBoxes.Length <= VoxelBoxPreviewLiveScanLimit)
        {
            for (int i = 0; i < scan; i++)
            {
                if (!VoxelBoxPreviewChanged(i))
                    continue;
                RebuildVoxelBoxPreviewChunk(i / VoxelBoxPreviewChunkSize);
                rebuilt = true;
            }
        }

#if UNITY_EDITOR
        UnityEngine.Object[] selected = UnityEditor.Selection.GetFiltered(typeof(VoxelBoxPart), UnityEditor.SelectionMode.Editable | UnityEditor.SelectionMode.ExcludePrefab);
        if (selected != null)
        {
            for (int i = 0; i < selected.Length; i++)
            {
                VoxelBoxPart part = selected[i] as VoxelBoxPart;
                if (part == null || !part.transform.IsChildOf(generatedColliders))
                    continue;
                BoxCollider box = part.GetComponent<BoxCollider>();
                int index = IndexOfPreviewBox(box);
                if (index < 0 || !VoxelBoxPreviewChanged(index))
                    continue;
                RebuildVoxelBoxPreviewChunk(index / VoxelBoxPreviewChunkSize);
                rebuilt = true;
            }
        }
#endif

        if (rebuilt)
        {
            // Chunk rebuild already stored live pose.
        }
    }

    bool VoxelBoxPreviewChanged(int index)
    {
        BoxCollider box = voxelBoxPreviewBoxes[index];
        if (box == null)
            return false;
        return box.center != voxelBoxPreviewCenters[index]
            || box.size != voxelBoxPreviewSizes[index]
            || box.transform.position != voxelBoxPreviewPositions[index]
            || box.transform.rotation != voxelBoxPreviewRotations[index];
    }

    int IndexOfPreviewBox(BoxCollider box)
    {
        if (box == null || voxelBoxPreviewBoxes == null)
            return -1;
        for (int i = 0; i < voxelBoxPreviewBoxes.Length; i++)
        {
            if (voxelBoxPreviewBoxes[i] == box)
                return i;
        }

        return -1;
    }

    static Mesh CreateOwnedPreviewMesh(string meshName)
    {
        Mesh mesh = new Mesh();
        mesh.name = meshName;
        mesh.hideFlags = HideFlags.HideAndDontSave;
        mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt16;
        return mesh;
    }

    void ReleaseVoxelBoxPreview()
    {
        ClearVoxelBoxPreviewMeshes();
        voxelBoxPreviewBoxes = null;
        voxelBoxPreviewCenters = null;
        voxelBoxPreviewSizes = null;
        voxelBoxPreviewPositions = null;
        voxelBoxPreviewRotations = null;
        voxelBoxPreviewBuilt = 0;
        voxelBoxPreviewBuilding = false;
        voxelBoxPreviewCachedId = null;
        voxelBoxPreviewCachedParent = null;
        DestroyEditorMaterial(ref voxelBoxPreviewMaterial);
    }

    void ClearVoxelBoxPreviewMeshes()
    {
        DestroyPreviewMeshList(voxelBoxPreviewFaceMeshes);
        DestroyPreviewMeshList(voxelBoxPreviewEdgeMeshes);
        if (voxelBoxPreviewFaceMeshes != null)
            voxelBoxPreviewFaceMeshes.Clear();
        if (voxelBoxPreviewEdgeMeshes != null)
            voxelBoxPreviewEdgeMeshes.Clear();
    }

    void DestroyPreviewMeshList(List<Mesh> meshes)
    {
        if (meshes == null)
            return;
        for (int i = 0; i < meshes.Count; i++)
        {
            Mesh mesh = meshes[i];
            if (mesh == null)
                continue;
            if (Application.isPlaying)
                Destroy(mesh);
            else
                DestroyImmediate(mesh);
        }
    }
}
