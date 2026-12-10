using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using GsPhysicsToolkit.Core;
using UnityEngine;

namespace GsPhysicsToolkit.Physics
{
    public static class GaussianVoxelPreview
    {
        public const int MaxAxisResolution = 256;
        public const int MaxVoxelCount = 8000000;
        public const int MaxVoxelsPerGaussian = 32768;
        public const long MaxVoxelTests = 40000000L;
        public const int MaxGaussians = 2000000;
        public const int MaxPreviewCubes = 12000;
        public const float MinOpacity = 0.004f;
        const int ThreadGroupSize = 64;
        const int MaxThreadGroupsPerDimension = 65535;
        const float MinAxisLengthSqr = 1e-12f;
        const long MaxUploadBytes = 256L * 1024L * 1024L;

        public delegate bool Progress(float t, string message);

        public struct Result
        {
            public bool built;
            public string message;
            public Vector3 origin;
            public Vector3Int grid;
            public float voxelSize;
            public float extentK;
            public int occupied;
            public int previewCount;
            public int[] previewFlats;
            public int accepted;
            public int skippedOpacity;
            public int skippedOversized;
            public long estimatedTests;
            public long estimatedBytes;
        }

        // HLSL int4. Four ints keep the 16-byte stride; w is unused padding.
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct Int4
        {
            public int x;
            public int y;
            public int z;
            public int w;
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

        struct Accepted
        {
            public Vector3 mu;
            public Vector3 axisA;
            public Vector3 axisB;
            public Vector3 axisC;
            public float opacity;
            public Vector3 aabbMin;
            public Vector3 aabbMax;
        }

        public static bool TryBuild(
            SplatData splatData,
            Matrix4x4 rendererWorld,
            float voxelSize,
            float extentK,
            ComputeShader shader,
            Progress progress,
            out Result result)
        {
            result = new Result
            {
                voxelSize = voxelSize,
                extentK = extentK,
                message = "복셀을 만들지 못했습니다. 기존 Collider와 이전 미리보기를 유지합니다."
            };

            if (!GaussianWorldPose.IsUniformSimilarity(rendererWorld, out string poseReason))
            {
                result.message = poseReason + " 기존 Collider와 이전 미리보기를 유지합니다.";
                return false;
            }

            if (splatData == null || splatData.Positions == null || splatData.Count == 0 || splatData.Axes == null)
            {
                result.message = "SplatData 위치 또는 축이 없습니다. 기존 Collider와 이전 미리보기를 유지합니다.";
                return false;
            }

            if (shader == null || !shader.HasKernel("CSMain"))
            {
                result.message = "GaussianVoxelKernel이 없습니다. 기존 Collider와 이전 미리보기를 유지합니다.";
                return false;
            }

            if (float.IsNaN(voxelSize) || float.IsInfinity(voxelSize) || voxelSize < 0.01f)
            {
                result.message = "Voxel Size는 0.01 이상이어야 합니다. 값을 바꾸지 않았습니다.";
                return false;
            }

            if (float.IsNaN(extentK) || float.IsInfinity(extentK) || extentK <= 0f)
            {
                result.message = "영향 범위 k는 0보다 커야 합니다.";
                return false;
            }

            if (Cancelled(progress, 0.02f, "Gaussian 범위를 계산합니다."))
            {
                result.message = "복셀 생성을 취소했습니다. 기존 Collider와 이전 미리보기를 유지합니다.";
                return false;
            }

            if (!TryCollect(splatData, rendererWorld, voxelSize, extentK, progress, out Accepted[] accepted, out Vector3 origin, out int gridX, out int gridY, out int gridZ, ref result))
                return false;

            long voxelCount = (long)gridX * gridY * gridZ;
            long wordsLong = (voxelCount + 31L) >> 5;
            if (wordsLong <= 0 || wordsLong > int.MaxValue)
            {
                result.message = "점유 버퍼 크기를 계산할 수 없습니다. 기존 Collider와 이전 미리보기를 유지합니다.";
                return false;
            }

            int words = (int)wordsLong;
            long bytes = (long)accepted.Length * Marshal.SizeOf<GaussianStamp>() + wordsLong * sizeof(uint);
            result.estimatedBytes = bytes;
            result.grid = new Vector3Int(gridX, gridY, gridZ);
            result.origin = origin;
            if (bytes > MaxUploadBytes)
            {
                result.message = "예상 GPU 메모리가 " + (bytes / (1024 * 1024)) + "MB로 상한 256MB를 넘습니다. Voxel Size를 키우세요. 기존 Collider와 이전 미리보기를 유지합니다.";
                return false;
            }

            if (Cancelled(progress, 0.45f, "GPU 점유를 계산합니다."))
            {
                result.message = "복셀 생성을 취소했습니다. 기존 Collider와 이전 미리보기를 유지합니다.";
                return false;
            }

            GaussianStamp[] stamps = new GaussianStamp[accepted.Length];
            for (int i = 0; i < accepted.Length; i++)
            {
                Accepted gaussian = accepted[i];
                if (!TryCellRange(gaussian.aabbMin, gaussian.aabbMax, origin, voxelSize, gridX, gridY, gridZ,
                    out int minX, out int minY, out int minZ, out int maxX, out int maxY, out int maxZ))
                    continue;

                stamps[i] = new GaussianStamp
                {
                    position = new Vector4(gaussian.mu.x, gaussian.mu.y, gaussian.mu.z, gaussian.opacity),
                    axisA = new Vector4(gaussian.axisA.x, gaussian.axisA.y, gaussian.axisA.z, 0f),
                    axisB = new Vector4(gaussian.axisB.x, gaussian.axisB.y, gaussian.axisB.z, 0f),
                    axisC = new Vector4(gaussian.axisC.x, gaussian.axisC.y, gaussian.axisC.z, 0f),
                    cellMin = new Int4 { x = minX, y = minY, z = minZ, w = 0 },
                    cellMax = new Int4 { x = maxX, y = maxY, z = maxZ, w = 0 }
                };
            }

            uint[] occupancy = new uint[words];
            ComputeBuffer gaussianBuffer = null;
            ComputeBuffer occupancyBuffer = null;
            try
            {
                gaussianBuffer = new ComputeBuffer(stamps.Length, Marshal.SizeOf<GaussianStamp>());
                gaussianBuffer.SetData(stamps);
                occupancyBuffer = new ComputeBuffer(words, sizeof(uint));
                occupancyBuffer.SetData(occupancy);

                int kernel = shader.FindKernel("CSMain");
                shader.SetBuffer(kernel, "_Gaussians", gaussianBuffer);
                shader.SetBuffer(kernel, "_Occupancy", occupancyBuffer);
                shader.SetFloat("_VoxelSize", voxelSize);
                shader.SetFloat("_K2", extentK * extentK);
                shader.SetFloat("_MinOpacity", MinOpacity);
                shader.SetVector("_Origin", new Vector4(origin.x, origin.y, origin.z, 0f));
                shader.SetInt("_GridX", gridX);
                shader.SetInt("_GridY", gridY);
                shader.SetInt("_GridZ", gridZ);
                shader.SetInt("_GaussianCount", stamps.Length);
                shader.SetInt("_MaxVoxelsPerGaussian", MaxVoxelsPerGaussian);

                int totalGroups = Mathf.CeilToInt(stamps.Length / (float)ThreadGroupSize);
                int dispatchCount = Mathf.CeilToInt(totalGroups / (float)MaxThreadGroupsPerDimension);
                int groupOffset = 0;
                for (int batch = 0; batch < dispatchCount; batch++)
                {
                    if (Cancelled(progress, 0.5f + 0.4f * batch / Mathf.Max(dispatchCount, 1), "GPU 점유를 계산합니다."))
                    {
                        result.message = "복셀 생성을 취소했습니다. 기존 Collider와 이전 미리보기를 유지합니다.";
                        return false;
                    }

                    int groups = Mathf.Min(MaxThreadGroupsPerDimension, totalGroups - groupOffset);
                    shader.SetInt("_IndexOffset", groupOffset * ThreadGroupSize);
                    shader.Dispatch(kernel, groups, 1, 1);
                    groupOffset += groups;
                }

                occupancyBuffer.GetData(occupancy);
            }
            catch (Exception error)
            {
                result.message = "GPU 복셀화에 실패했습니다. 기존 Collider와 이전 미리보기를 유지합니다. " + error.Message;
                return false;
            }
            finally
            {
                if (gaussianBuffer != null)
                    gaussianBuffer.Release();
                if (occupancyBuffer != null)
                    occupancyBuffer.Release();
            }

            int occupied = CountOccupied(occupancy, (int)voxelCount);
            int[] flats = SamplePreview(occupancy, gridX, gridY, gridZ, occupied, out int previewCount);
            result.built = true;
            result.origin = origin;
            result.grid = new Vector3Int(gridX, gridY, gridZ);
            result.occupied = occupied;
            result.previewCount = previewCount;
            result.previewFlats = flats;
            result.accepted = accepted.Length;
            result.message = "월드 축 격자에 타원 점유를 기록했습니다. Collider는 만들지 않았습니다.";
            return true;
        }

        static bool TryCollect(
            SplatData splatData,
            Matrix4x4 rendererWorld,
            float voxelSize,
            float extentK,
            Progress progress,
            out Accepted[] accepted,
            out Vector3 origin,
            out int gridX,
            out int gridY,
            out int gridZ,
            ref Result result)
        {
            accepted = null;
            origin = Vector3.zero;
            gridX = gridY = gridZ = 0;
            Vector3[] positions = splatData.Positions;
            Vector3[] axes = splatData.Axes;
            Color[] colors = splatData.Colors;
            bool hasOpacity = colors != null && colors.Length >= positions.Length;
            var kept = new List<Accepted>(1024);
            bool hasBounds = false;
            Vector3 boundsMin = Vector3.zero;
            Vector3 boundsMax = Vector3.zero;
            long tests = 0;

            for (int i = 0; i < positions.Length; i++)
            {
                if ((i & 4095) == 0 && Cancelled(progress, 0.05f + 0.3f * i / Mathf.Max(positions.Length, 1), "Gaussian 범위를 계산합니다."))
                {
                    result.message = "복셀 생성을 취소했습니다. 기존 Collider와 이전 미리보기를 유지합니다.";
                    return false;
                }

                if (!TryAxes(axes, i, out Vector3 axisA, out Vector3 axisB, out Vector3 axisC))
                    continue;
                if (!IsFinite(positions[i]) || !IsFinite(axisA) || !IsFinite(axisB) || !IsFinite(axisC))
                    continue;

                float opacity = hasOpacity ? colors[i].a : 1f;
                if (float.IsNaN(opacity) || float.IsInfinity(opacity) || opacity < MinOpacity)
                {
                    result.skippedOpacity++;
                    continue;
                }

                GaussianWorldPose.ToWorldGaussian(rendererWorld, positions[i], axisA, axisB, axisC, out Vector3 mu, out axisA, out axisB, out axisC);
                if (!IsFinite(mu) || !IsFinite(axisA) || !IsFinite(axisB) || !IsFinite(axisC))
                    continue;
                if (axisA.sqrMagnitude <= MinAxisLengthSqr || axisB.sqrMagnitude <= MinAxisLengthSqr || axisC.sqrMagnitude <= MinAxisLengthSqr)
                    continue;

                Vector3 radius = EllipsoidRadius(axisA, axisB, axisC, extentK);
                if (!IsFinite(radius))
                    continue;
                long spanEstimate = EstimateSpan(radius, voxelSize);
                if (spanEstimate > MaxVoxelsPerGaussian)
                {
                    result.skippedOversized++;
                    continue;
                }

                if (kept.Count >= MaxGaussians)
                {
                    result.message = "Gaussian이 상한 " + MaxGaussians + "개를 넘습니다. 기존 Collider와 이전 미리보기를 유지합니다.";
                    return false;
                }

                Vector3 aabbMin = mu - radius;
                Vector3 aabbMax = mu + radius;
                if (!hasBounds)
                {
                    boundsMin = aabbMin;
                    boundsMax = aabbMax;
                    hasBounds = true;
                }
                else
                {
                    boundsMin = Vector3.Min(boundsMin, aabbMin);
                    boundsMax = Vector3.Max(boundsMax, aabbMax);
                }

                tests += spanEstimate;
                kept.Add(new Accepted
                {
                    mu = mu,
                    axisA = axisA,
                    axisB = axisB,
                    axisC = axisC,
                    opacity = opacity,
                    aabbMin = aabbMin,
                    aabbMax = aabbMax
                });
            }

            result.estimatedTests = tests;
            result.accepted = kept.Count;
            if (!hasBounds || kept.Count == 0)
            {
                result.message = "유효한 Gaussian이 없습니다. 기존 Collider와 이전 미리보기를 유지합니다.";
                return false;
            }

            if (tests > MaxVoxelTests)
            {
                result.message = "예상 복셀 검사가 " + tests + "회로 상한 " + MaxVoxelTests + "회를 넘습니다. Voxel Size를 키우거나 영향 범위를 줄이세요. 기존 Collider와 이전 미리보기를 유지합니다.";
                return false;
            }

            if (!TryAxisCount(boundsMin.x, boundsMax.x, voxelSize, out gridX)
                || !TryAxisCount(boundsMin.y, boundsMax.y, voxelSize, out gridY)
                || !TryAxisCount(boundsMin.z, boundsMax.z, voxelSize, out gridZ))
            {
                result.message = "격자 축이 상한 " + MaxAxisResolution + "을 넘거나 계산할 수 없습니다. Voxel Size를 키우세요. 값은 바꾸지 않았습니다. 기존 Collider와 이전 미리보기를 유지합니다.";
                return false;
            }

            long voxelCount = (long)gridX * gridY * gridZ;
            if (gridX > MaxAxisResolution || gridY > MaxAxisResolution || gridZ > MaxAxisResolution || voxelCount > MaxVoxelCount)
            {
                result.message = "격자가 제한을 넘습니다. " + gridX + " x " + gridY + " x " + gridZ +
                    " = " + voxelCount + "칸. 상한은 축 " + MaxAxisResolution + ", 총 " + MaxVoxelCount +
                    "칸입니다. Voxel Size를 키우세요. 기존 Collider와 이전 미리보기를 유지합니다.";
                return false;
            }

            origin = boundsMin;
            accepted = kept.ToArray();
            return true;
        }

        static bool TryAxisCount(float min, float max, float voxelSize, out int count)
        {
            count = 0;
            float extent = max - min;
            if (float.IsNaN(extent) || float.IsInfinity(extent) || extent < 0f)
                return false;
            float cells = Mathf.Max(extent, voxelSize) / voxelSize;
            if (float.IsNaN(cells) || float.IsInfinity(cells) || cells > MaxAxisResolution)
                return false;
            count = Mathf.Max(1, Mathf.CeilToInt(cells));
            return count <= MaxAxisResolution;
        }

        static long EstimateSpan(Vector3 radius, float voxelSize)
        {
            long spanX = AxisSpan(radius.x, voxelSize);
            long spanY = AxisSpan(radius.y, voxelSize);
            long spanZ = AxisSpan(radius.z, voxelSize);
            if (spanX <= 0 || spanY <= 0 || spanZ <= 0)
                return long.MaxValue;
            if (spanX > MaxVoxelsPerGaussian || spanY > MaxVoxelsPerGaussian || spanZ > MaxVoxelsPerGaussian)
                return long.MaxValue;
            return spanX * spanY * spanZ;
        }

        static long AxisSpan(float radius, float voxelSize)
        {
            if (float.IsNaN(radius) || float.IsInfinity(radius) || radius < 0f)
                return long.MaxValue;
            float cells = (radius * 2f) / voxelSize + 1f;
            if (float.IsNaN(cells) || float.IsInfinity(cells) || cells > MaxVoxelsPerGaussian)
                return long.MaxValue;
            return Math.Max(1, Mathf.CeilToInt(cells));
        }

        static bool TryCellRange(
            Vector3 aabbMin,
            Vector3 aabbMax,
            Vector3 origin,
            float voxelSize,
            int gridX,
            int gridY,
            int gridZ,
            out int minX,
            out int minY,
            out int minZ,
            out int maxX,
            out int maxY,
            out int maxZ)
        {
            minX = Mathf.FloorToInt((aabbMin.x - origin.x) / voxelSize);
            minY = Mathf.FloorToInt((aabbMin.y - origin.y) / voxelSize);
            minZ = Mathf.FloorToInt((aabbMin.z - origin.z) / voxelSize);
            maxX = Mathf.FloorToInt((aabbMax.x - origin.x) / voxelSize);
            maxY = Mathf.FloorToInt((aabbMax.y - origin.y) / voxelSize);
            maxZ = Mathf.FloorToInt((aabbMax.z - origin.z) / voxelSize);
            if (maxX < 0 || maxY < 0 || maxZ < 0 || minX >= gridX || minY >= gridY || minZ >= gridZ)
            {
                minX = minY = minZ = 0;
                maxX = maxY = maxZ = -1;
                return false;
            }

            minX = Mathf.Clamp(minX, 0, gridX - 1);
            minY = Mathf.Clamp(minY, 0, gridY - 1);
            minZ = Mathf.Clamp(minZ, 0, gridZ - 1);
            maxX = Mathf.Clamp(maxX, 0, gridX - 1);
            maxY = Mathf.Clamp(maxY, 0, gridY - 1);
            maxZ = Mathf.Clamp(maxZ, 0, gridZ - 1);
            long span = (long)(maxX - minX + 1) * (maxY - minY + 1) * (maxZ - minZ + 1);
            return span > 0 && span <= MaxVoxelsPerGaussian;
        }

        static Vector3 EllipsoidRadius(Vector3 axisA, Vector3 axisB, Vector3 axisC, float extentK)
        {
            float rx = extentK * Mathf.Sqrt(axisA.x * axisA.x + axisB.x * axisB.x + axisC.x * axisC.x);
            float ry = extentK * Mathf.Sqrt(axisA.y * axisA.y + axisB.y * axisB.y + axisC.y * axisC.y);
            float rz = extentK * Mathf.Sqrt(axisA.z * axisA.z + axisB.z * axisB.z + axisC.z * axisC.z);
            return new Vector3(rx, ry, rz);
        }

        static int CountOccupied(uint[] occupancy, int voxelCount)
        {
            int occupied = 0;
            int fullWords = voxelCount >> 5;
            for (int wordIndex = 0; wordIndex < fullWords && wordIndex < occupancy.Length; wordIndex++)
            {
                uint word = occupancy[wordIndex];
                while (word != 0)
                {
                    occupied++;
                    word &= word - 1;
                }
            }

            int tailBits = voxelCount & 31;
            if (tailBits != 0 && fullWords < occupancy.Length)
            {
                uint tail = occupancy[fullWords] & ((1u << tailBits) - 1u);
                while (tail != 0)
                {
                    occupied++;
                    tail &= tail - 1;
                }
            }

            return occupied;
        }

        static int[] SamplePreview(uint[] occupancy, int gridX, int gridY, int gridZ, int occupied, out int previewCount)
        {
            previewCount = 0;
            if (occupied <= 0)
                return Array.Empty<int>();

            int stride = occupied <= MaxPreviewCubes ? 1 : (occupied + MaxPreviewCubes - 1) / MaxPreviewCubes;
            int capacity = (occupied + stride - 1) / stride;
            var flats = new List<int>(Mathf.Min(capacity, MaxPreviewCubes));
            int seen = 0;
            int voxelCount = gridX * gridY * gridZ;
            for (int wordIndex = 0; wordIndex < occupancy.Length; wordIndex++)
            {
                uint word = occupancy[wordIndex];
                if (word == 0)
                    continue;
                for (int bit = 0; bit < 32; bit++)
                {
                    if ((word & (1u << bit)) == 0)
                        continue;
                    int flat = wordIndex * 32 + bit;
                    if (flat < 0 || flat >= voxelCount)
                        continue;
                    if (seen % stride == 0)
                        flats.Add(flat);
                    seen++;
                }
            }

            previewCount = flats.Count;
            return flats.ToArray();
        }

        static bool TryAxes(Vector3[] axes, int index, out Vector3 axisA, out Vector3 axisB, out Vector3 axisC)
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

        static bool Cancelled(Progress progress, float t, string message)
        {
            return progress != null && progress(Mathf.Clamp01(t), message);
        }
    }
}
