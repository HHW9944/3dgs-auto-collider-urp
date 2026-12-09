using GsPhysicsToolkit.Core;
using System.Diagnostics;
using UnityEngine;

namespace GsPhysicsToolkit.Physics
{
    public class DensityCompute : MonoBehaviour
    {
        const int ThreadGroupSize = 64;
        const int MaxThreadGroupsPerDimension = 65535;
        const int MaxGaussianAwareVoxels = 64 * 64 * 64;
        const int MaxGaussianAwareColliders = 30000;
        const int GaussianMaxHalfExtent = 4;
        const float GaussianQuantizeScale = 1000f;
        const float GaussianMinOpacity = 0.004f;
        const float GaussianMinScaleSq = 1e-10f;

        public float VoxelSize = 0.2f;
        public int DensityThreshold = 5;
        public ComputeShader densityShader;
        public Vector3Int GridSize = new Vector3Int(64, 64, 64);
        public Transform collidersParent;
        [HideInInspector] public Vector3 lastMinBounds;
        [HideInInspector] public bool hasLastBounds;

        public void GenerateColliders(SplatData splatData, Transform targetTransform)
        {
            Stopwatch sw = Stopwatch.StartNew();
            if (!TryRunDensity(splatData, out uint[] results, out Vector3 min))
                return;

            PrepareLocalColliderParent(targetTransform);

            VoxelMerger.GenerateCollidersFromVoxelData(results, VoxelSize, DensityThreshold, GridSize, collidersParent, min);

            int voxelCount = 0;
            for (int i = 0; i < results.Length; i++)
            {
                if (results[i] >= DensityThreshold) voxelCount++;
            }

            int colliderCount = collidersParent.childCount;

            sw.Stop();

            UnityEngine.Debug.Log(
                $"[DensityCompute] 임계값 이상 Voxel: {voxelCount}, Box Collider: {colliderCount}");

            GaussianPerfLogger.LogStats(
                splatData.name,
                splatData.Count,
                colliderCount,
                sw.ElapsedMilliseconds
            );
        }

        public SurfaceBuildReport GenerateSurfaceColliders(SplatData splatData, Transform targetTransform, SurfaceColliderSettings settings)
        {
            Stopwatch sw = Stopwatch.StartNew();
            if (!TryRunDensity(splatData, out uint[] results, out Vector3 min))
                return default;

            long gpuMilliseconds = sw.ElapsedMilliseconds;
            PrepareLocalColliderParent(targetTransform);
            SurfaceBuildReport report = SurfaceColliderBuilder.Build(
                splatData.Positions,
                results,
                min,
                VoxelSize,
                GridSize,
                DensityThreshold,
                settings,
                collidersParent);
            report.gpuMilliseconds = gpuMilliseconds;
            sw.Stop();
            UnityEngine.Debug.Log(report.ToLogString());
            GaussianPerfLogger.LogStats(
                splatData.name,
                splatData.Count,
                report.orientedCount + report.neighborAccepted + report.legacyFallbackCount,
                sw.ElapsedMilliseconds);
            return report;
        }

        public bool GenerateGaussianAwareColliders(
            SplatData splatData,
            Transform targetTransform,
            float influenceSigma,
            float occupancyThreshold,
            SurfaceColliderSettings surfaceSettings)
        {
            Stopwatch sw = Stopwatch.StartNew();
            if (!TryAccumulateGaussianAware(
                splatData,
                influenceSigma,
                out uint[] results,
                out Vector3 min,
                out float voxelSize,
                out _))
                return false;

            uint thresholdUnits = (uint)Mathf.Clamp(
                Mathf.RoundToInt(Mathf.Clamp(occupancyThreshold, 0.05f, 1.5f) * GaussianQuantizeScale),
                1,
                1000000);
            int occupied = 0;
            for (int i = 0; i < results.Length; i++)
            {
                if (results[i] >= thresholdUnits)
                {
                    results[i] = 1;
                    occupied++;
                }
                else
                {
                    results[i] = 0;
                }
            }

            if (occupied == 0)
            {
                UnityEngine.Debug.LogError(
                    "[DensityCompute] Gaussian-Aware 점유 Voxel이 없습니다. 점유 임계값을 낮추세요. 기존 Collider를 유지합니다. " +
                    $"임계값 {occupancyThreshold:F3} ({thresholdUnits} / {GaussianQuantizeScale:F0}).");
                return false;
            }

            if (occupied > MaxGaussianAwareColliders)
            {
                UnityEngine.Debug.LogError(
                    "[DensityCompute] Gaussian-Aware 점유 Voxel " + occupied +
                    "개가 상한 " + MaxGaussianAwareColliders +
                    "개를 넘습니다. 점유 임계값을 높이면 박스가 줄어듭니다. GameObject를 만들지 않았고 기존 Collider를 유지합니다.");
                return false;
            }

            if (!SurfaceColliderBuilder.HasExposedCell(results, GridSize, 1))
            {
                UnityEngine.Debug.LogError(
                    "[DensityCompute] Gaussian-Aware 점유는 있지만 노출된 표면 Voxel이 없습니다. 기존 Collider를 유지합니다.");
                return false;
            }

            VoxelSize = voxelSize;
            lastMinBounds = min;
            hasLastBounds = true;
            PrepareLocalColliderParent(targetTransform);
            if (collidersParent == null)
            {
                UnityEngine.Debug.LogError("[DensityCompute] Collider 부모가 없습니다. 기존 Collider를 유지합니다.");
                return false;
            }

            SurfaceBuildReport report = SurfaceColliderBuilder.Build(
                splatData.Positions,
                results,
                min,
                voxelSize,
                GridSize,
                1,
                surfaceSettings,
                collidersParent,
                true);
            sw.Stop();
            if (!report.built)
            {
                UnityEngine.Debug.LogError("[DensityCompute] Gaussian-Aware 표면 Collider를 만들지 못했습니다. 기존 Collider를 유지합니다.");
                return false;
            }

            int finalCount = report.orientedCount + report.neighborAccepted + report.legacyFallbackCount;
            UnityEngine.Debug.Log(
                "[GaussianAware] 점유 " + occupied +
                ", 표면 " + report.surfaceCandidates +
                ", PCA " + report.orientedCount +
                ", 이웃 " + report.neighborAccepted +
                ", Fallback " + report.legacyFallbackCount +
                ", 최종 " + finalCount +
                ", 시간 " + sw.ElapsedMilliseconds + " ms");
            return true;
        }

        bool TryAccumulateGaussianAware(
            SplatData splatData,
            float influenceSigma,
            out uint[] results,
            out Vector3 min,
            out float voxelSize,
            out int packedCount)
        {
            results = null;
            min = Vector3.zero;
            voxelSize = 0f;
            packedCount = 0;
            if (splatData == null || splatData.Positions == null || splatData.Count == 0)
            {
                UnityEngine.Debug.LogError("[DensityCompute] Gaussian-Aware에 필요한 SplatData가 없습니다. 기존 Collider를 유지합니다.");
                return false;
            }

            if (densityShader == null || !densityShader.HasKernel("CSGaussianAware"))
            {
                UnityEngine.Debug.LogError("[DensityCompute] CSGaussianAware 커널이 없습니다. DensityKernel.compute를 다시 임포트하세요. 기존 Collider를 유지합니다.");
                return false;
            }

            long voxelCount = (long)GridSize.x * GridSize.y * GridSize.z;
            if (GridSize.x < 1 || GridSize.y < 1 || GridSize.z < 1 || voxelCount > MaxGaussianAwareVoxels)
            {
                UnityEngine.Debug.LogError(
                    "[DensityCompute] Gaussian-Aware 격자는 각 축 1 이상, 전체 64³ 이하만 사용합니다. 현재 " +
                    GridSize + ". 고해상도 격자는 만들지 않습니다. 기존 Collider를 유지합니다.");
                return false;
            }

            if (!TryPackGaussians(splatData, out Vector4[] packed, out packedCount))
                return false;

            min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            int finitePositions = 0;
            for (int i = 0; i < splatData.Positions.Length; i++)
            {
                Vector3 pos = splatData.Positions[i];
                if (float.IsNaN(pos.x) || float.IsInfinity(pos.x))
                    continue;
                min = Vector3.Min(min, pos);
                max = Vector3.Max(max, pos);
                finitePositions++;
            }

            if (finitePositions == 0)
            {
                UnityEngine.Debug.LogError("[DensityCompute] 유효한 위치가 없습니다. 기존 Collider를 유지합니다.");
                return false;
            }

            Vector3 size = max - min;
            size.x = Mathf.Max(size.x, 0.01f);
            size.y = Mathf.Max(size.y, 0.01f);
            size.z = Mathf.Max(size.z, 0.01f);
            voxelSize = Mathf.Max(size.x / GridSize.x, size.y / GridSize.y, size.z / GridSize.z, 0.01f);
            influenceSigma = Mathf.Clamp(influenceSigma, 1f, 4f);

            int totalGroups = Mathf.CeilToInt(packedCount / (float)ThreadGroupSize);
            int dispatchCount = Mathf.CeilToInt(totalGroups / (float)MaxThreadGroupsPerDimension);
            results = new uint[GridSize.x * GridSize.y * GridSize.z];
            ComputeBuffer gaussianBuffer = null;
            ComputeBuffer gridBuffer = null;
            try
            {
                gaussianBuffer = new ComputeBuffer(packedCount * 4, sizeof(float) * 4);
                gaussianBuffer.SetData(packed);
                gridBuffer = new ComputeBuffer(results.Length, sizeof(uint));
                gridBuffer.SetData(results);

                int kernel = densityShader.FindKernel("CSGaussianAware");
                densityShader.SetBuffer(kernel, "_GaussianPackets", gaussianBuffer);
                densityShader.SetBuffer(kernel, "_VoxelGrid", gridBuffer);
                densityShader.SetFloat("_VoxelSize", voxelSize);
                densityShader.SetVector("_MinBounds", new Vector4(min.x, min.y, min.z, 0f));
                densityShader.SetInts("_GridSizeX", GridSize.x);
                densityShader.SetInts("_GridSizeY", GridSize.y);
                densityShader.SetInts("_GridSizeZ", GridSize.z);
                densityShader.SetInt("_PointCount", packedCount);
                densityShader.SetFloat("_InfluenceSigma", influenceSigma);
                densityShader.SetFloat("_QuantizeScale", GaussianQuantizeScale);
                densityShader.SetInt("_MaxHalfExtent", GaussianMaxHalfExtent);

                int groupOffset = 0;
                for (int batchIndex = 0; batchIndex < dispatchCount; batchIndex++)
                {
                    int groupsThisDispatch = Mathf.Min(MaxThreadGroupsPerDimension, totalGroups - groupOffset);
                    densityShader.SetInt("_IndexOffset", groupOffset * ThreadGroupSize);
                    densityShader.Dispatch(kernel, groupsThisDispatch, 1, 1);
                    groupOffset += groupsThisDispatch;
                }

                gridBuffer.GetData(results);
            }
            catch (System.Exception exception)
            {
                UnityEngine.Debug.LogError(
                    "[DensityCompute] Gaussian-Aware GPU 처리에 실패했습니다. 기존 Collider를 유지합니다. " + exception.Message);
                results = null;
                return false;
            }
            finally
            {
                if (gaussianBuffer != null)
                    gaussianBuffer.Release();
                if (gridBuffer != null)
                    gridBuffer.Release();
            }

            return true;
        }

        bool TryPackGaussians(SplatData splatData, out Vector4[] packed, out int packedCount)
        {
            packed = null;
            packedCount = 0;
            if (splatData.Axes == null || splatData.Colors == null
                || splatData.Axes.Length < splatData.Count * 3
                || splatData.Colors.Length < splatData.Count)
            {
                UnityEngine.Debug.LogError(
                    "[DensityCompute] Gaussian-Aware에는 Position, Scale, Rotation, Opacity가 모두 있는 SplatData가 필요합니다. 기존 Collider를 유지합니다.");
                return false;
            }

            int count = splatData.Count;
            int valid = 0;
            for (int i = 0; i < count; i++)
            {
                if (IsGaussianUsable(splatData, i))
                    valid++;
            }

            if (valid == 0)
            {
                UnityEngine.Debug.LogError(
                    "[DensityCompute] 사용할 수 있는 Gaussian이 없습니다. 스케일이 없거나 불투명도가 너무 낮습니다. 기존 Collider를 유지합니다.");
                return false;
            }

            if (valid > 2000000)
            {
                UnityEngine.Debug.LogError(
                    "[DensityCompute] Gaussian-Aware는 한 번에 200만 개까지만 GPU에 올립니다. 현재 " + valid +
                    "개입니다. 기존 Collider를 유지합니다.");
                return false;
            }

            try
            {
                packed = new Vector4[valid * 4];
            }
            catch (System.Exception exception)
            {
                UnityEngine.Debug.LogError(
                    "[DensityCompute] Gaussian 버퍼를 만들지 못했습니다. 기존 Collider를 유지합니다. " + exception.Message);
                return false;
            }

            int write = 0;
            for (int i = 0; i < count; i++)
            {
                if (!IsGaussianUsable(splatData, i))
                    continue;

                Vector3 position = splatData.Positions[i];
                int offset = write * 4;
                packed[offset] = new Vector4(position.x, position.y, position.z, splatData.Colors[i].a);
                packed[offset + 1] = FlipStoredAxis(splatData.Axes[i * 3]);
                packed[offset + 2] = FlipStoredAxis(splatData.Axes[i * 3 + 1]);
                packed[offset + 3] = FlipStoredAxis(splatData.Axes[i * 3 + 2]);
                write++;
            }

            packedCount = write;
            return true;
        }

        static bool IsGaussianUsable(SplatData splatData, int index)
        {
            Vector3 position = splatData.Positions[index];
            if (!IsFinite(position))
                return false;

            float opacity = splatData.Colors[index].a;
            if (float.IsNaN(opacity) || float.IsInfinity(opacity) || opacity < GaussianMinOpacity)
                return false;

            Vector3 axisX = splatData.Axes[index * 3];
            Vector3 axisY = splatData.Axes[index * 3 + 1];
            Vector3 axisZ = splatData.Axes[index * 3 + 2];
            if (!IsFinite(axisX) || !IsFinite(axisY) || !IsFinite(axisZ))
                return false;

            return axisX.sqrMagnitude >= GaussianMinScaleSq
                && axisY.sqrMagnitude >= GaussianMinScaleSq
                && axisZ.sqrMagnitude >= GaussianMinScaleSq;
        }

        // SplatData 위치는 (-px,-py,-pz)라 렌더러 localScale (-1,-1,-1)의 aras-p 위치와 같다.
        // 저장된 축은 quaternion (-rot_1,-rot_2,rot_3,rot_0)이라 PLY 공분산의 Z 반사다.
        // 각 축의 Z를 뒤집으면 렌더러와 같은 타원체(공분산)가 된다. 축 방향의 부호는 공분산에 영향이 없다.
        static Vector4 FlipStoredAxis(Vector3 axis)
        {
            return new Vector4(axis.x, axis.y, -axis.z, 0f);
        }

        static bool IsFinite(Vector3 value)
        {
            return !float.IsNaN(value.x) && !float.IsNaN(value.y) && !float.IsNaN(value.z)
                && !float.IsInfinity(value.x) && !float.IsInfinity(value.y) && !float.IsInfinity(value.z);
        }

        bool TryRunDensity(SplatData splatData, out uint[] results, out Vector3 min)
        {
            results = null;
            min = Vector3.zero;
            if (splatData == null || splatData.Count == 0)
                return false;

            min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            int validCount = 0;

            foreach (var pos in splatData.Positions)
            {
                if (float.IsNaN(pos.x) || float.IsInfinity(pos.x)) continue;
                min = Vector3.Min(min, pos);
                max = Vector3.Max(max, pos);
                validCount++;
            }

            if (validCount == 0)
                return false;

            lastMinBounds = min;
            hasLastBounds = true;
            Vector3 size = max - min;
            size.x = Mathf.Max(size.x, 0.01f);
            size.y = Mathf.Max(size.y, 0.01f);
            size.z = Mathf.Max(size.z, 0.01f);
            VoxelSize = Mathf.Max(size.x / GridSize.x, size.y / GridSize.y, size.z / GridSize.z, 0.01f);

            int totalGroups = Mathf.CeilToInt(splatData.Count / (float)ThreadGroupSize);
            int dispatchCount = Mathf.CeilToInt(totalGroups / (float)MaxThreadGroupsPerDimension);
            UnityEngine.Debug.Log(
                $"[DensityCompute] Gaussian 총개수: {splatData.Count}, 전체 Dispatch 그룹 수: {totalGroups}, Dispatch 실행 횟수: {dispatchCount}, VoxelSize: {VoxelSize}, DensityThreshold: {DensityThreshold}, 좌표계: 로컬");

            ComputeBuffer posBuffer = null;
            ComputeBuffer gridBuffer = null;
            results = new uint[GridSize.x * GridSize.y * GridSize.z];

            try
            {
                posBuffer = new ComputeBuffer(splatData.Count, sizeof(float) * 3);
                posBuffer.SetData(splatData.Positions);

                gridBuffer = new ComputeBuffer(GridSize.x * GridSize.y * GridSize.z, sizeof(uint));
                gridBuffer.SetData(results);

                int kernel = densityShader.FindKernel("CSMain");
                densityShader.SetBuffer(kernel, "_Positions", posBuffer);
                densityShader.SetBuffer(kernel, "_VoxelGrid", gridBuffer);
                densityShader.SetFloat("_VoxelSize", VoxelSize);
                densityShader.SetVector("_MinBounds", new Vector4(min.x, min.y, min.z, 0));
                densityShader.SetInts("_GridSizeX", GridSize.x);
                densityShader.SetInts("_GridSizeY", GridSize.y);
                densityShader.SetInts("_GridSizeZ", GridSize.z);
                densityShader.SetInt("_PointCount", splatData.Count);

                int groupOffset = 0;
                for (int batchIndex = 0; batchIndex < dispatchCount; batchIndex++)
                {
                    int groupsThisDispatch = Mathf.Min(MaxThreadGroupsPerDimension, totalGroups - groupOffset);
                    int startIndex = groupOffset * ThreadGroupSize;
                    int batchCount = Mathf.Min(groupsThisDispatch * ThreadGroupSize, splatData.Count - startIndex);

                    densityShader.SetInt("_IndexOffset", startIndex);
                    densityShader.Dispatch(kernel, groupsThisDispatch, 1, 1);
                    UnityEngine.Debug.Log(
                        $"[DensityCompute] 배치 {batchIndex + 1}/{dispatchCount}: 시작 인덱스 {startIndex}, 처리 대상 {batchCount}개");

                    groupOffset += groupsThisDispatch;
                }

                gridBuffer.GetData(results);
            }
            finally
            {
                if (posBuffer != null) posBuffer.Release();
                if (gridBuffer != null) gridBuffer.Release();
            }

            return true;
        }

        void PrepareLocalColliderParent(Transform targetTransform)
        {
            if (collidersParent == null)
            {
                GameObject colliderRoot = new GameObject("Gaussian_Colliders_Root");
                colliderRoot.transform.SetParent(targetTransform, false);
                collidersParent = colliderRoot.transform;
            }
            else if (collidersParent != targetTransform && !collidersParent.IsChildOf(targetTransform))
            {
                collidersParent.SetParent(targetTransform, false);
            }

            if (collidersParent == targetTransform)
                return;

            collidersParent.localPosition = Vector3.zero;
            collidersParent.localRotation = Quaternion.identity;
            collidersParent.localScale = Vector3.one;
        }
    }
}
