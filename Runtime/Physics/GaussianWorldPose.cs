using UnityEngine;

namespace GsPhysicsToolkit.Physics
{
    public static class GaussianWorldPose
    {
        public static bool IsUniformSimilarity(Matrix4x4 matrix, out string reason)
        {
            Vector3 columnX = matrix.GetColumn(0);
            Vector3 columnY = matrix.GetColumn(1);
            Vector3 columnZ = matrix.GetColumn(2);
            float lengthX = columnX.magnitude;
            float lengthY = columnY.magnitude;
            float lengthZ = columnZ.magnitude;
            if (lengthX < 1e-5f || lengthY < 1e-5f || lengthZ < 1e-5f
                || float.IsNaN(lengthX) || float.IsNaN(lengthY) || float.IsNaN(lengthZ)
                || float.IsInfinity(lengthX) || float.IsInfinity(lengthY) || float.IsInfinity(lengthZ))
            {
                reason = "Scale이 0이거나 유한하지 않아 복셀화를 중단했습니다.";
                return false;
            }

            float maxLength = Mathf.Max(lengthX, Mathf.Max(lengthY, lengthZ));
            float minLength = Mathf.Min(lengthX, Mathf.Min(lengthY, lengthZ));
            if ((maxLength - minLength) / maxLength > 0.001f)
            {
                reason = "비균일 Scale은 지원하지 않습니다. 세 축 배율을 같게 맞춘 뒤 다시 생성하세요. 현재 " +
                    lengthX.ToString("F4") + ", " + lengthY.ToString("F4") + ", " + lengthZ.ToString("F4");
                return false;
            }

            float orthogonality = 0.001f * maxLength * maxLength;
            if (Mathf.Abs(Vector3.Dot(columnX, columnY)) > orthogonality
                || Mathf.Abs(Vector3.Dot(columnY, columnZ)) > orthogonality
                || Mathf.Abs(Vector3.Dot(columnZ, columnX)) > orthogonality)
            {
                reason = "Transform에 전단이 있어 복셀화를 중단했습니다.";
                return false;
            }

            reason = null;
            return true;
        }

        // SplatData position is (-ply). The renderer matrix already contains localScale (-1,-1,-1),
        // so one MultiplyPoint(-splat) matches the rendered world position. Axes use the same map once.
        public static void ToWorldGaussian(
            Matrix4x4 rendererWorld,
            Vector3 localPosition,
            Vector3 localAxisA,
            Vector3 localAxisB,
            Vector3 localAxisC,
            out Vector3 worldPosition,
            out Vector3 worldAxisA,
            out Vector3 worldAxisB,
            out Vector3 worldAxisC)
        {
            worldPosition = rendererWorld.MultiplyPoint(new Vector3(-localPosition.x, -localPosition.y, -localPosition.z));
            worldAxisA = rendererWorld.MultiplyVector(new Vector3(-localAxisA.x, -localAxisA.y, -localAxisA.z));
            worldAxisB = rendererWorld.MultiplyVector(new Vector3(-localAxisB.x, -localAxisB.y, -localAxisB.z));
            worldAxisC = rendererWorld.MultiplyVector(new Vector3(-localAxisC.x, -localAxisC.y, -localAxisC.z));
        }
    }
}
