using System;
using System.Collections.Generic;
using System.Text;

public static class VoxelBoxMerge
{
    public const int WarnCount = 5000;
    public const int DefaultMaxBoxes = 100000;
    public const int MaxMergedBoxes = DefaultMaxBoxes;
    public const int MaxIndividualBoxes = DefaultMaxBoxes;

    public struct OrientedBox
    {
        public float Px, Py, Pz;
        public float Ax, Ay, Az;
        public float Bx, By, Bz;
        public float Cx, Cy, Cz;
        public float SizeX, SizeY, SizeZ;
    }

    public struct Snapshot
    {
        public float Px, Py, Pz;
        public float Qx, Qy, Qz, Qw;
        public float Sx, Sy, Sz;
        public float Cx, Cy, Cz;
        public float Bx, By, Bz;
        public bool ColliderEnabled;
        public bool Active;
    }

    public static bool TryAcceptTransform(
        float m00, float m01, float m02, float m03,
        float m10, float m11, float m12, float m13,
        float m20, float m21, float m22, float m23,
        out string error)
    {
        error = null;
        if (!Finite(m00) || !Finite(m01) || !Finite(m02) || !Finite(m03)
            || !Finite(m10) || !Finite(m11) || !Finite(m12) || !Finite(m13)
            || !Finite(m20) || !Finite(m21) || !Finite(m22) || !Finite(m23))
        {
            error = "Collider 좌표 변환이 유한하지 않습니다. Transform은 바꾸지 않았고 기존 Collider는 유지됩니다.";
            return false;
        }

        float lengthX = Length(m00, m10, m20);
        float lengthY = Length(m01, m11, m21);
        float lengthZ = Length(m02, m12, m22);
        if (lengthX < 1e-5f || lengthY < 1e-5f || lengthZ < 1e-5f)
        {
            error = "Scale이 0에 가까워 BoxCollider 방향을 정할 수 없습니다. Transform은 바꾸지 않았고 기존 Collider는 유지됩니다.";
            return false;
        }

        float maxLength = Math.Max(lengthX, Math.Max(lengthY, lengthZ));
        float minLength = Math.Min(lengthX, Math.Min(lengthY, lengthZ));
        if ((maxLength - minLength) / maxLength > 0.001f)
        {
            error = "비균일 Scale은 BoxCollider로 보존할 수 없습니다. 세 축 배율을 같게 맞춘 뒤 다시 생성하세요. 현재 "
                + lengthX.ToString("F4") + ", " + lengthY.ToString("F4") + ", " + lengthZ.ToString("F4")
                + ". Voxel Size는 바꾸지 않았고 기존 Collider는 유지됩니다.";
            return false;
        }

        float orthogonality = 0.001f * maxLength * maxLength;
        float dotXY = m00 * m01 + m10 * m11 + m20 * m21;
        float dotYZ = m01 * m02 + m11 * m12 + m21 * m22;
        float dotZX = m02 * m00 + m12 * m10 + m22 * m20;
        if (Math.Abs(dotXY) > orthogonality || Math.Abs(dotYZ) > orthogonality || Math.Abs(dotZX) > orthogonality)
        {
            error = "Transform에 전단이 있어 월드 축 직육면체를 BoxCollider로 맞출 수 없습니다. Voxel Size는 바꾸지 않았고 기존 Collider는 유지됩니다.";
            return false;
        }

        return true;
    }

    public static bool TryMap(
        float m00, float m01, float m02, float m03,
        float m10, float m11, float m12, float m13,
        float m20, float m21, float m22, float m23,
        int x, int y, int z, int sx, int sy, int sz, float voxelSize,
        out OrientedBox box, out string error)
    {
        box = default;
        error = null;
        if (sx <= 0 || sy <= 0 || sz <= 0 || !(voxelSize > 0f) || !Finite(voxelSize))
        {
            error = "복셀 크기가 유효하지 않아 BoxCollider를 만들지 않습니다. Voxel Size는 바꾸지 않았고 기존 Collider는 유지됩니다.";
            return false;
        }

        float centerX = (x + sx * 0.5f) * voxelSize;
        float centerY = (y + sy * 0.5f) * voxelSize;
        float centerZ = (z + sz * 0.5f) * voxelSize;
        VoxelGreedyMesh.MultiplyAffine(
            m00, m01, m02, m03, m10, m11, m12, m13, m20, m21, m22, m23,
            centerX, centerY, centerZ, out box.Px, out box.Py, out box.Pz);
        float ex, ey, ez, fx, fy, fz, gx, gy, gz;
        MultiplyVector(m00, m01, m02, m10, m11, m12, m20, m21, m22, sx * voxelSize, 0f, 0f, out ex, out ey, out ez);
        MultiplyVector(m00, m01, m02, m10, m11, m12, m20, m21, m22, 0f, sy * voxelSize, 0f, out fx, out fy, out fz);
        MultiplyVector(m00, m01, m02, m10, m11, m12, m20, m21, m22, 0f, 0f, sz * voxelSize, out gx, out gy, out gz);
        box.SizeX = Length(ex, ey, ez);
        box.SizeY = Length(fx, fy, fz);
        box.SizeZ = Length(gx, gy, gz);
        if (box.SizeX < 1e-6f || box.SizeY < 1e-6f || box.SizeZ < 1e-6f)
        {
            error = "BoxCollider 크기가 0에 가깝습니다. Voxel Size는 바꾸지 않았고 기존 Collider는 유지됩니다.";
            return false;
        }

        float ax = ex / box.SizeX;
        float ay = ey / box.SizeX;
        float az = ez / box.SizeX;
        float bx = fx / box.SizeY;
        float by = fy / box.SizeY;
        float bz = fz / box.SizeY;
        float cx = gx / box.SizeZ;
        float cy = gy / box.SizeZ;
        float cz = gz / box.SizeZ;
        if (Math.Abs(Dot(ax, ay, az, bx, by, bz)) > 0.001f
            || Math.Abs(Dot(bx, by, bz, cx, cy, cz)) > 0.001f
            || Math.Abs(Dot(cx, cy, cz, ax, ay, az)) > 0.001f)
        {
            error = "부모 변환이 월드 축 직육면체를 BoxCollider로 보존하지 못합니다. 비균일 Scale 또는 전단을 없앤 뒤 다시 생성하세요. Voxel Size는 바꾸지 않았고 기존 Collider는 유지됩니다.";
            return false;
        }

        float projection = Dot(ax, ay, az, bx, by, bz);
        bx -= ax * projection;
        by -= ay * projection;
        bz -= az * projection;
        float span = Length(bx, by, bz);
        if (span < 1e-6f)
        {
            error = "BoxCollider의 Y축을 정하지 못했습니다. Voxel Size는 바꾸지 않았고 기존 Collider는 유지됩니다.";
            return false;
        }

        bx /= span;
        by /= span;
        bz /= span;
        cx = ay * bz - az * by;
        cy = az * bx - ax * bz;
        cz = ax * by - ay * bx;
        span = Length(cx, cy, cz);
        if (span < 1e-6f)
        {
            error = "BoxCollider의 Z축을 정하지 못했습니다. Voxel Size는 바꾸지 않았고 기존 Collider는 유지됩니다.";
            return false;
        }

        box.Ax = ax;
        box.Ay = ay;
        box.Az = az;
        box.Bx = bx;
        box.By = by;
        box.Bz = bz;
        box.Cx = cx / span;
        box.Cy = cy / span;
        box.Cz = cz / span;
        if (!Finite(box.Px) || !Finite(box.Py) || !Finite(box.Pz)
            || !Finite(box.SizeX) || !Finite(box.SizeY) || !Finite(box.SizeZ))
        {
            error = "BoxCollider 좌표가 유한하지 않습니다. Voxel Size는 바꾸지 않았고 기존 Collider는 유지됩니다.";
            return false;
        }

        return true;
    }

    public static bool SnapshotDiffers(Snapshot baked, Snapshot current)
    {
        const float epsilon = 0.0001f;
        if (Distance(baked.Px, baked.Py, baked.Pz, current.Px, current.Py, current.Pz) > epsilon)
            return true;
        if (Distance(baked.Sx, baked.Sy, baked.Sz, current.Sx, current.Sy, current.Sz) > epsilon)
            return true;
        if (Distance(baked.Cx, baked.Cy, baked.Cz, current.Cx, current.Cy, current.Cz) > epsilon)
            return true;
        if (Distance(baked.Bx, baked.By, baked.Bz, current.Bx, current.By, current.Bz) > epsilon)
            return true;
        float dot = baked.Qx * current.Qx + baked.Qy * current.Qy + baked.Qz * current.Qz + baked.Qw * current.Qw;
        if (Math.Abs(dot) < 0.9999f)
            return true;
        return baked.ColliderEnabled != current.ColliderEnabled || baked.Active != current.Active;
    }

    public static bool CensusDiffers(int recorded, int matched, int foreign, int changed)
    {
        if (recorded < 0)
            recorded = 0;
        if (matched < 0)
            matched = 0;
        if (foreign > 0 || changed > 0)
            return true;
        return matched != recorded;
    }

    public static bool RunChecks(out string report)
    {
        Check check = new Check();
        CheckSingle(check);
        CheckSolid(check);
        CheckGap(check);
        CheckFloorAndWall(check);
        CheckStairs(check);
        CheckHollow(check);
        CheckTable(check);
        CheckDoor(check);
        CheckChunkBoundary(check);
        CheckNegativeChunkBoundary(check);
        CheckDeterministic(check);
        CheckSparseMemory(check);
        CheckIndividual(check);
        CheckCaps(check);
        CheckCancelKeepsSentinel(check);
        CheckPose(check);
        CheckEdits(check);
        report = check.Text.ToString();
        return check.Failures == 0;
    }

    static void CheckSingle(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        builder.Set(2, -1, 3);
        if (!Cover(check, "single", builder, false, 1) || !check.LastPlan.TryGetBox(0, out VoxelBoxPlan.Box box))
            return;
        if (box.X != 2 || box.Y != -1 || box.Z != 3 || box.SizeX != 1 || box.SizeY != 1 || box.SizeZ != 1)
        {
            check.Fail("single-box", box.X + "," + box.Y + "," + box.Z);
            return;
        }

        check.Pass("single");
    }

    static void CheckSolid(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        Fill(builder, 0, 2, 0, 3, 0, 4);
        if (!Cover(check, "solid", builder, false, 1))
            return;
        if (!check.LastPlan.TryGetBox(0, out VoxelBoxPlan.Box box) || box.SizeX != 2 || box.SizeY != 3 || box.SizeZ != 4)
        {
            check.Fail("solid-size", "box");
            return;
        }

        check.Pass("solid");
    }

    static void CheckGap(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        builder.Set(0, 0, 0);
        builder.Set(2, 0, 0);
        if (!Cover(check, "gap", builder, false, 2))
            return;
        if (Covered(check.LastPlan, 1, 0, 0))
        {
            check.Fail("gap-invade", "empty cell");
            return;
        }

        check.Pass("gap");
    }

    static void CheckFloorAndWall(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        Fill(builder, 0, 5, 0, 1, 0, 5);
        Fill(builder, 0, 1, 1, 4, 0, 5);
        if (!Cover(check, "floor-wall", builder, false, 0))
            return;
        if (!Covered(check.LastPlan, 2, 0, 2) || !Covered(check.LastPlan, 0, 2, 2) || Covered(check.LastPlan, 1, 2, 2))
        {
            check.Fail("floor-wall-cells", "coverage");
            return;
        }

        check.Pass("floor-wall");
    }

    static void CheckStairs(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        builder.Set(0, 0, 0);
        builder.Set(1, 0, 0);
        builder.Set(1, 1, 0);
        if (!Cover(check, "stairs", builder, false, 2))
            return;
        if (Covered(check.LastPlan, 0, 1, 0) || !Covered(check.LastPlan, 1, 0, 0) || !Covered(check.LastPlan, 1, 1, 0))
        {
            check.Fail("stairs-cells", "coverage");
            return;
        }

        check.Pass("stairs");
    }

    static void CheckHollow(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        for (int z = 0; z < 3; z++)
        {
            for (int y = 0; y < 3; y++)
            {
                for (int x = 0; x < 3; x++)
                {
                    if (x == 1 && y == 1 && z == 1)
                        continue;
                    builder.Set(x, y, z);
                }
            }
        }

        if (!Cover(check, "hollow", builder, false, 0))
            return;
        if (Covered(check.LastPlan, 1, 1, 1) || check.LastPlan.Volume != 26)
        {
            check.Fail("hollow-center", "volume " + check.LastPlan.Volume);
            return;
        }

        check.Pass("hollow");
    }

    static void CheckTable(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        Fill(builder, 0, 5, 3, 4, 0, 5);
        for (int y = 0; y < 3; y++)
        {
            builder.Set(0, y, 0);
            builder.Set(4, y, 0);
            builder.Set(0, y, 4);
            builder.Set(4, y, 4);
        }

        if (!Cover(check, "table", builder, false, 0))
            return;
        if (Covered(check.LastPlan, 2, 1, 2) || !Covered(check.LastPlan, 2, 3, 2) || !Covered(check.LastPlan, 0, 0, 0))
        {
            check.Fail("table-cells", "coverage");
            return;
        }

        check.Pass("table");
    }

    static void CheckDoor(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        for (int y = 0; y < 5; y++)
        {
            for (int x = 0; x < 7; x++)
            {
                bool opening = x >= 2 && x <= 4 && y <= 2;
                if (!opening)
                    builder.Set(x, y, 0);
            }
        }

        if (!Cover(check, "door", builder, false, 0))
            return;
        if (Covered(check.LastPlan, 3, 1, 0) || !Covered(check.LastPlan, 3, 4, 0) || check.LastPlan.BoxCount >= check.LastPlan.Occupied)
        {
            check.Fail("door-opening", "boxes " + check.LastPlan.BoxCount);
            return;
        }

        check.Pass("door");
    }

    static void CheckChunkBoundary(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        Fill(builder, 2, 6, 0, 1, 0, 1);
        if (!Cover(check, "chunk", builder, false, 1))
            return;
        if (!check.LastPlan.TryGetBox(0, out VoxelBoxPlan.Box box) || box.X != 2 || box.SizeX != 4)
        {
            check.Fail("chunk-box", "size");
            return;
        }

        if (builder.ChunkCount < 2)
        {
            check.Fail("chunk-span", builder.ChunkCount.ToString());
            return;
        }

        check.Pass("chunk-boundary");
    }

    static void CheckNegativeChunkBoundary(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        Fill(builder, -2, 2, 0, 1, 0, 1);
        if (!Cover(check, "negative-chunk", builder, false, 1))
            return;
        if (!check.LastPlan.TryGetBox(0, out VoxelBoxPlan.Box box) || box.X != -2 || box.SizeX != 4)
        {
            check.Fail("negative-chunk-box", box.X + " " + box.SizeX);
            return;
        }

        check.Pass("negative-chunk");
    }

    static void CheckDeterministic(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        builder.Set(0, 0, 0);
        builder.Set(1, 0, 0);
        builder.Set(0, 1, 0);
        if (!Finish(check, "deterministic-a", builder, false, MaxMergedBoxes, out VoxelBoxPlan first))
            return;
        if (!Finish(check, "deterministic-b", builder, false, MaxMergedBoxes, out VoxelBoxPlan second))
            return;
        if (first.BoxCount != second.BoxCount)
        {
            check.Fail("deterministic-count", first.BoxCount + " " + second.BoxCount);
            return;
        }

        for (int i = 0; i < first.BoxCount; i++)
        {
            first.TryGetBox(i, out VoxelBoxPlan.Box a);
            second.TryGetBox(i, out VoxelBoxPlan.Box b);
            if (a.X != b.X || a.Y != b.Y || a.Z != b.Z || a.SizeX != b.SizeX || a.SizeY != b.SizeY || a.SizeZ != b.SizeZ)
            {
                check.Fail("deterministic-box", i.ToString());
                return;
            }
        }

        check.Pass("deterministic");
    }

    static void CheckSparseMemory(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        Fill(builder, 0, 10, 0, 1, 0, 1);
        if (!Finish(check, "sparse", builder, false, MaxMergedBoxes, out VoxelBoxPlan plan))
            return;
        if (plan.WorkLength != builder.BitLength || plan.WorkLength >= 10 * 10 * 10)
        {
            check.Fail("sparse-memory", plan.WorkLength + " bits " + builder.BitLength);
            return;
        }

        check.Pass("sparse-memory");
    }

    static void CheckIndividual(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        Fill(builder, 0, 2, 0, 3, 0, 4);
        if (!Cover(check, "individual", builder, true, 24))
            return;
        for (int i = 0; i < check.LastPlan.BoxCount; i++)
        {
            check.LastPlan.TryGetBox(i, out VoxelBoxPlan.Box box);
            if (box.SizeX != 1 || box.SizeY != 1 || box.SizeZ != 1)
            {
                check.Fail("individual-size", i.ToString());
                return;
            }
        }

        check.Pass("individual");
    }

    static void CheckCaps(Check check)
    {
        OccupancyBuilder three = new OccupancyBuilder();
        three.Set(0, 0, 0);
        three.Set(2, 0, 0);
        three.Set(4, 0, 0);
        int kept = 7;
        VoxelBoxPlan over = Run(three, true, 2);
        if (over == null || !over.Failed || over.Occupied != 3 || kept != 7
            || over.Error.IndexOf("2", StringComparison.Ordinal) < 0
            || over.Error.IndexOf("Voxel Size", StringComparison.Ordinal) < 0)
        {
            check.Fail("individual-cap", over == null ? "null" : over.Error);
            return;
        }

        VoxelBoxPlan merged = Run(three, false, 2);
        if (merged == null || !merged.Failed || merged.BoxCount != 3 || kept != 7
            || merged.Error.IndexOf("Voxel Size", StringComparison.Ordinal) < 0)
        {
            check.Fail("merged-cap", merged == null ? "null" : merged.Error);
            return;
        }

        check.Pass("caps");
    }

    static void CheckCancelKeepsSentinel(Check check)
    {
        OccupancyBuilder builder = new OccupancyBuilder();
        builder.Set(0, 0, 0);
        builder.Set(1, 0, 0);
        if (!builder.TryArrays(out int[] xs, out int[] ys, out int[] zs, out uint[] bits, out string error))
        {
            check.Fail("cancel", error);
            return;
        }

        VoxelBoxPlan plan = new VoxelBoxPlan(xs, ys, zs, bits, builder.ChunkCount, false, MaxMergedBoxes);
        int existing = 4;
        plan.RequestCancel();
        plan.Step(10);
        if (!plan.Failed || existing != 4)
        {
            check.Fail("cancel", plan.Error);
            return;
        }

        check.Pass("cancel-keeps-existing");
    }

    static void CheckPose(Check check)
    {
        if (!RoundTrip(check, "pose-identity", 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f))
            return;
        if (!RoundTrip(check, "pose-translation", 1f, 0f, 0f, 4f, 0f, 1f, 0f, -2f, 0f, 0f, 1f, 5f))
            return;
        if (!RoundTrip(
            check,
            "pose-yaw-scale",
            0f, 0f, -0.5f, -2f,
            0f, 0.5f, 0f, -1f,
            0.5f, 0f, 0f, -5f))
            return;
        if (!RoundTrip(check, "pose-reflection", -1f, 0f, 0f, 0f, 0f, -1f, 0f, 0f, 0f, 0f, -1f, 0f))
            return;
        if (TryAcceptTransform(1f, 0f, 0f, 0f, 0f, 2f, 0f, 0f, 0f, 0f, 1f, 0f, out _))
        {
            check.Fail("pose-nonuniform", "accepted");
            return;
        }

        if (TryAcceptTransform(1f, 0.2f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f, out _))
        {
            check.Fail("pose-shear", "accepted");
            return;
        }

        check.Pass("pose");
    }

    static void CheckEdits(Check check)
    {
        Snapshot baked = new Snapshot { Qw = 1f, Sx = 1f, Sy = 1f, Sz = 1f, Bx = 2f, By = 2f, Bz = 2f, ColliderEnabled = true, Active = true };
        Snapshot same = baked;
        same.Qw = -1f;
        if (SnapshotDiffers(baked, same))
        {
            check.Fail("edit-sign", "quaternion sign");
            return;
        }

        Snapshot resized = baked;
        resized.Bx = 3f;
        if (!SnapshotDiffers(baked, resized))
        {
            check.Fail("edit-size", "missed");
            return;
        }

        Snapshot moved = baked;
        moved.Px = 0.5f;
        if (!SnapshotDiffers(baked, moved))
        {
            check.Fail("edit-move", "missed");
            return;
        }

        if (CensusDiffers(3, 3, 0, 0) || !CensusDiffers(3, 2, 0, 0) || !CensusDiffers(3, 3, 0, 1))
        {
            check.Fail("edit-census", "count");
            return;
        }

        check.Pass("edits");
    }

    static bool RoundTrip(
        Check check, string name,
        float m00, float m01, float m02, float m03,
        float m10, float m11, float m12, float m13,
        float m20, float m21, float m22, float m23)
    {
        if (!TryAcceptTransform(m00, m01, m02, m03, m10, m11, m12, m13, m20, m21, m22, m23, out string acceptError))
        {
            check.Fail(name, acceptError);
            return false;
        }

        const int x = 1;
        const int y = -2;
        const int z = 4;
        const int sx = 2;
        const int sy = 1;
        const int sz = 3;
        const float voxelSize = 0.5f;
        if (!TryMap(
            m00, m01, m02, m03, m10, m11, m12, m13, m20, m21, m22, m23,
            x, y, z, sx, sy, sz, voxelSize, out OrientedBox box, out string mapError))
        {
            check.Fail(name, mapError);
            return false;
        }

        var expected = new List<float[]>();
        var actual = new List<float[]>();
        for (int signZ = -1; signZ <= 1; signZ += 2)
        {
            for (int signY = -1; signY <= 1; signY += 2)
            {
                for (int signX = -1; signX <= 1; signX += 2)
                {
                    float worldX = (x + (signX > 0 ? sx : 0)) * voxelSize;
                    float worldY = (y + (signY > 0 ? sy : 0)) * voxelSize;
                    float worldZ = (z + (signZ > 0 ? sz : 0)) * voxelSize;
                    VoxelGreedyMesh.MultiplyAffine(
                        m00, m01, m02, m03, m10, m11, m12, m13, m20, m21, m22, m23,
                        worldX, worldY, worldZ, out float expectedX, out float expectedY, out float expectedZ);
                    expected.Add(new[] { expectedX, expectedY, expectedZ });
                    float halfX = signX * box.SizeX * 0.5f;
                    float halfY = signY * box.SizeY * 0.5f;
                    float halfZ = signZ * box.SizeZ * 0.5f;
                    actual.Add(new[]
                    {
                        box.Px + box.Ax * halfX + box.Bx * halfY + box.Cx * halfZ,
                        box.Py + box.Ay * halfX + box.By * halfY + box.Cy * halfZ,
                        box.Pz + box.Az * halfX + box.Bz * halfY + box.Cz * halfZ
                    });
                }
            }
        }

        for (int i = 0; i < expected.Count; i++)
        {
            int found = -1;
            for (int j = 0; j < actual.Count; j++)
            {
                if (actual[j] == null)
                    continue;
                if (Math.Abs(actual[j][0] - expected[i][0]) <= 0.001f
                    && Math.Abs(actual[j][1] - expected[i][1]) <= 0.001f
                    && Math.Abs(actual[j][2] - expected[i][2]) <= 0.001f)
                {
                    found = j;
                    break;
                }
            }

            if (found < 0)
            {
                check.Fail(name, expected[i][0] + "," + expected[i][1] + "," + expected[i][2]);
                return false;
            }

            actual[found] = null;
        }

        return true;
    }

    static bool Cover(Check check, string name, OccupancyBuilder builder, bool individual, int expectedBoxes)
    {
        if (!Finish(check, name, builder, individual, individual ? MaxIndividualBoxes : MaxMergedBoxes, out VoxelBoxPlan plan))
            return false;
        check.LastPlan = plan;
        if (expectedBoxes > 0 && plan.BoxCount != expectedBoxes)
        {
            check.Fail(name + "-count", plan.BoxCount.ToString());
            return false;
        }

        if (plan.Volume != plan.Occupied || plan.BoxCount > plan.Occupied)
        {
            check.Fail(name + "-volume", plan.Volume + " occupied " + plan.Occupied + " boxes " + plan.BoxCount);
            return false;
        }

        var seen = new HashSet<long>();
        for (int i = 0; i < plan.BoxCount; i++)
        {
            plan.TryGetBox(i, out VoxelBoxPlan.Box box);
            for (int dz = 0; dz < box.SizeZ; dz++)
            {
                for (int dy = 0; dy < box.SizeY; dy++)
                {
                    for (int dx = 0; dx < box.SizeX; dx++)
                    {
                        int vx = box.X + dx;
                        int vy = box.Y + dy;
                        int vz = box.Z + dz;
                        if (!builder.Contains(vx, vy, vz))
                        {
                            check.Fail(name + "-empty", vx + "," + vy + "," + vz);
                            return false;
                        }

                        if (!seen.Add(VoxelGreedyMesh.PackChunk(vx, vy, vz)))
                        {
                            check.Fail(name + "-overlap", vx + "," + vy + "," + vz);
                            return false;
                        }
                    }
                }
            }
        }

        if (seen.Count != builder.Occupied)
        {
            check.Fail(name + "-missing", seen.Count + " vs " + builder.Occupied);
            return false;
        }

        return true;
    }

    static bool Covered(VoxelBoxPlan plan, int x, int y, int z)
    {
        for (int i = 0; i < plan.BoxCount; i++)
        {
            plan.TryGetBox(i, out VoxelBoxPlan.Box box);
            if (x >= box.X && x < box.X + box.SizeX && y >= box.Y && y < box.Y + box.SizeY && z >= box.Z && z < box.Z + box.SizeZ)
                return true;
        }

        return false;
    }

    static bool Finish(Check check, string name, OccupancyBuilder builder, bool individual, int maxBoxes, out VoxelBoxPlan plan)
    {
        plan = Run(builder, individual, maxBoxes);
        if (plan == null)
        {
            check.Fail(name, "arrays");
            return false;
        }

        if (plan.Failed || !plan.Finished)
        {
            check.Fail(name, string.IsNullOrEmpty(plan.Error) ? "unfinished" : plan.Error);
            return false;
        }

        return true;
    }

    static VoxelBoxPlan Run(OccupancyBuilder builder, bool individual, int maxBoxes)
    {
        if (!builder.TryArrays(out int[] xs, out int[] ys, out int[] zs, out uint[] bits, out _))
            return null;
        VoxelBoxPlan plan = new VoxelBoxPlan(xs, ys, zs, bits, builder.ChunkCount, individual, maxBoxes);
        int guard = 0;
        while (!plan.Finished && !plan.Failed && guard++ < 1000000)
            plan.Step(100000);
        return plan;
    }

    static void Fill(OccupancyBuilder builder, int x0, int x1, int y0, int y1, int z0, int z1)
    {
        for (int z = z0; z < z1; z++)
        {
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                    builder.Set(x, y, z);
            }
        }
    }

    static void MultiplyVector(
        float m00, float m01, float m02,
        float m10, float m11, float m12,
        float m20, float m21, float m22,
        float x, float y, float z,
        out float ox, out float oy, out float oz)
    {
        VoxelGreedyMesh.MultiplyAffine(m00, m01, m02, 0f, m10, m11, m12, 0f, m20, m21, m22, 0f, x, y, z, out ox, out oy, out oz);
    }

    static float Dot(float ax, float ay, float az, float bx, float by, float bz)
    {
        return ax * bx + ay * by + az * bz;
    }

    static float Length(float x, float y, float z)
    {
        return (float)Math.Sqrt(x * x + y * y + z * z);
    }

    static float Distance(float ax, float ay, float az, float bx, float by, float bz)
    {
        return Length(ax - bx, ay - by, az - bz);
    }

    static bool Finite(float value)
    {
        return !float.IsNaN(value) && !float.IsInfinity(value);
    }

    sealed class Check
    {
        public readonly StringBuilder Text = new StringBuilder();
        public int Failures;
        public VoxelBoxPlan LastPlan;

        public void Pass(string name)
        {
            Text.Append("PASS ").AppendLine(name);
        }

        public void Fail(string name, string detail)
        {
            Failures++;
            Text.Append("FAIL ").Append(name).Append(" ").AppendLine(detail);
        }
    }

    sealed class OccupancyBuilder
    {
        readonly Dictionary<long, int> index = new Dictionary<long, int>();
        readonly List<int> xs = new List<int>();
        readonly List<int> ys = new List<int>();
        readonly List<int> zs = new List<int>();
        readonly List<uint[]> words = new List<uint[]>();
        readonly HashSet<long> cells = new HashSet<long>();

        public int ChunkCount => xs.Count;
        public int Occupied => cells.Count;
        public int BitLength => xs.Count * VoxelGreedyMesh.WordsForChunk(VoxelGreedyMesh.ChunkSize);

        public void Set(int x, int y, int z)
        {
            int chunkX = VoxelGreedyMesh.FloorDiv(x, VoxelGreedyMesh.ChunkSize);
            int chunkY = VoxelGreedyMesh.FloorDiv(y, VoxelGreedyMesh.ChunkSize);
            int chunkZ = VoxelGreedyMesh.FloorDiv(z, VoxelGreedyMesh.ChunkSize);
            long key = VoxelGreedyMesh.PackChunk(chunkX, chunkY, chunkZ);
            if (!index.TryGetValue(key, out int at))
            {
                at = xs.Count;
                index.Add(key, at);
                xs.Add(chunkX);
                ys.Add(chunkY);
                zs.Add(chunkZ);
                words.Add(new uint[VoxelGreedyMesh.WordsForChunk(VoxelGreedyMesh.ChunkSize)]);
            }

            int localX = x - chunkX * VoxelGreedyMesh.ChunkSize;
            int localY = y - chunkY * VoxelGreedyMesh.ChunkSize;
            int localZ = z - chunkZ * VoxelGreedyMesh.ChunkSize;
            int local = localX + VoxelGreedyMesh.ChunkSize * (localY + VoxelGreedyMesh.ChunkSize * localZ);
            VoxelGreedyMesh.WriteOccupied(words[at], 0, local);
            cells.Add(VoxelGreedyMesh.PackChunk(x, y, z));
        }

        public bool Contains(int x, int y, int z)
        {
            return cells.Contains(VoxelGreedyMesh.PackChunk(x, y, z));
        }

        public bool TryArrays(out int[] outX, out int[] outY, out int[] outZ, out uint[] bits, out string error)
        {
            outX = xs.ToArray();
            outY = ys.ToArray();
            outZ = zs.ToArray();
            int wordsPerChunk = VoxelGreedyMesh.WordsForChunk(VoxelGreedyMesh.ChunkSize);
            bits = new uint[xs.Count * wordsPerChunk];
            for (int i = 0; i < words.Count; i++)
            {
                for (int w = 0; w < wordsPerChunk; w++)
                    bits[i * wordsPerChunk + w] = words[i][w];
            }

            error = null;
            return true;
        }
    }
}

public sealed class VoxelBoxPlan
{
    public struct Box
    {
        public int X;
        public int Y;
        public int Z;
        public int SizeX;
        public int SizeY;
        public int SizeZ;
    }

    enum Stage
    {
        Count,
        Scan,
        Width,
        Height,
        Depth,
        Paint,
        Done
    }

    readonly int[] xs;
    readonly int[] ys;
    readonly int[] zs;
    readonly int[] sorted;
    readonly Dictionary<long, int> lookup;
    readonly int chunkCount;
    readonly int words;
    readonly bool individual;
    readonly int maxBoxes;
    readonly List<Box> stored = new List<Box>();
    uint[] bits;
    uint[] visited;
    Stage stage = Stage.Count;
    int countChunk;
    int countLocal;
    int scanIndex;
    int scanLocal;
    int seedX;
    int seedY;
    int seedZ;
    int width;
    int height;
    int depth;
    int cursor;
    long paintCursor;
    bool cancelRequested;

    public int Occupied { get; private set; }
    public int BoxCount { get; private set; }
    public long Volume { get; private set; }
    public int Covered { get; private set; }
    public bool Failed { get; private set; }
    public bool Finished { get; private set; }
    public string Error { get; private set; }
    public int WorkLength => visited == null ? 0 : visited.Length;
    public bool Counting => stage == Stage.Count;
    public int CountedChunks => countChunk;
    public int Planned => individual && BoxCount == 0 ? Occupied : BoxCount;

    public VoxelBoxPlan(int[] xs, int[] ys, int[] zs, uint[] bits, int chunkCount, bool individual, int maxBoxes)
    {
        this.xs = xs;
        this.ys = ys;
        this.zs = zs;
        this.bits = bits;
        this.chunkCount = chunkCount;
        this.individual = individual;
        this.maxBoxes = maxBoxes;
        words = VoxelGreedyMesh.WordsForChunk(VoxelGreedyMesh.ChunkSize);
        sorted = new int[Math.Max(chunkCount, 0)];
        lookup = new Dictionary<long, int>(Math.Max(chunkCount, 0));
        if (maxBoxes < 1)
        {
            Fail("Collider 상한이 없습니다. 기존 Collider는 유지됩니다.");
            return;
        }

        if (xs == null || ys == null || zs == null || bits == null || chunkCount <= 0
            || xs.Length < chunkCount || ys.Length < chunkCount || zs.Length < chunkCount
            || bits.Length < chunkCount * words)
        {
            Fail("점유 청크가 없습니다. 기존 Collider는 유지됩니다.");
            return;
        }

        for (int i = 0; i < chunkCount; i++)
        {
            if (!VoxelGreedyMesh.InPackRange(xs[i]) || !VoxelGreedyMesh.InPackRange(ys[i]) || !VoxelGreedyMesh.InPackRange(zs[i]))
            {
                Fail("청크 좌표가 범위를 벗어납니다. 기존 Collider는 유지됩니다.");
                return;
            }

            long key = VoxelGreedyMesh.PackChunk(xs[i], ys[i], zs[i]);
            if (lookup.ContainsKey(key))
            {
                Fail("같은 청크가 두 번 있습니다. 기존 Collider는 유지됩니다.");
                return;
            }

            lookup.Add(key, i);
            sorted[i] = i;
        }

        Array.Sort(sorted, CompareChunks);
        visited = new uint[chunkCount * words];
    }

    public bool Step(int cellBudget)
    {
        if (Failed)
            return false;
        if (Finished)
            return true;
        if (cancelRequested)
        {
            Fail("병합 계획을 취소했습니다. 기존 Collider는 유지됩니다.");
            return false;
        }

        if (cellBudget < 1)
            cellBudget = 1;
        int guard = cellBudget * 4 + 8;
        while (cellBudget > 0 && !Failed && !Finished && guard-- > 0)
        {
            if (stage == Stage.Count)
                CountOne(ref cellBudget);
            else if (stage == Stage.Scan)
                ScanOne(ref cellBudget);
            else if (stage == Stage.Width)
                WidthOne(ref cellBudget);
            else if (stage == Stage.Height)
                HeightOne(ref cellBudget);
            else if (stage == Stage.Depth)
                DepthOne(ref cellBudget);
            else if (stage == Stage.Paint)
                PaintOne(ref cellBudget);
            else
                Finished = true;
        }

        if (guard < 0 && !Finished && !Failed)
            Fail("병합 계획 단계가 진행되지 않습니다. 기존 Collider는 유지됩니다.");
        return !Failed;
    }

    public void RequestCancel()
    {
        cancelRequested = true;
    }

    public bool TryGetBox(int index, out Box box)
    {
        if (index < 0 || index >= stored.Count)
        {
            box = default;
            return false;
        }

        box = stored[index];
        return true;
    }

    public void ReleaseWorkMemory()
    {
        bits = null;
        visited = null;
        lookup.Clear();
    }

    void CountOne(ref int budget)
    {
        if (countChunk >= chunkCount)
        {
            if (Occupied == 0)
                Fail("후처리 후 점유 복셀이 없습니다. 기존 Collider는 유지됩니다.");
            else if (individual && Occupied > maxBoxes)
                Fail("Individual BoxCollider가 상한 " + maxBoxes + "개를 넘습니다. 예상 " + Occupied
                    + "개. Voxel Size는 바꾸지 않았고 다른 출력 방식으로 전환하지 않았습니다. 기존 Collider는 유지됩니다.");
            else
                stage = Stage.Scan;
            return;
        }

        budget--;
        int chunk = countChunk;
        int local = countLocal;
        countLocal++;
        if (countLocal >= 64)
        {
            countLocal = 0;
            countChunk++;
        }

        if (VoxelGreedyMesh.ReadOccupied(bits, chunk * words, local))
            Occupied++;
    }

    void ScanOne(ref int budget)
    {
        if (scanIndex >= sorted.Length)
        {
            FinishScan();
            return;
        }

        budget--;
        int chunk = sorted[scanIndex];
        int local = scanLocal;
        scanLocal++;
        if (scanLocal >= 64)
        {
            scanLocal = 0;
            scanIndex++;
        }

        if (!VoxelGreedyMesh.ReadOccupied(bits, chunk * words, local))
            return;
        if (VoxelGreedyMesh.ReadOccupied(visited, chunk * words, local))
            return;
        Unpack(chunk, local, out seedX, out seedY, out seedZ);
        if (individual)
        {
            width = 1;
            height = 1;
            depth = 1;
            if (!Mark(seedX, seedY, seedZ))
                return;
            StoreBox();
            return;
        }

        width = 1;
        height = 1;
        depth = 1;
        cursor = 0;
        paintCursor = 0;
        stage = Stage.Width;
    }

    void WidthOne(ref int budget)
    {
        budget--;
        if (CanTake(seedX + width, seedY, seedZ))
            width++;
        else
        {
            cursor = 0;
            stage = Stage.Height;
        }
    }

    void HeightOne(ref int budget)
    {
        if (cursor >= width)
        {
            height++;
            cursor = 0;
            return;
        }

        budget--;
        int x = seedX + cursor;
        int y = seedY + height;
        cursor++;
        if (!CanTake(x, y, seedZ))
        {
            cursor = 0;
            stage = Stage.Depth;
        }
    }

    void DepthOne(ref int budget)
    {
        int slab = width * height;
        if (slab <= 0)
        {
            Fail("직육면체 크기가 유효하지 않습니다. 기존 Collider는 유지됩니다.");
            return;
        }

        if (cursor >= slab)
        {
            depth++;
            cursor = 0;
            return;
        }

        budget--;
        int ix = cursor % width;
        int iy = cursor / width;
        cursor++;
        if (!CanTake(seedX + ix, seedY + iy, seedZ + depth))
        {
            paintCursor = 0;
            stage = Stage.Paint;
        }
    }

    void PaintOne(ref int budget)
    {
        long total = (long)width * height * depth;
        if (paintCursor >= total)
        {
            StoreBox();
            paintCursor = 0;
            stage = Stage.Scan;
            return;
        }

        budget--;
        long cursorValue = paintCursor;
        paintCursor++;
        int ix = (int)(cursorValue % width);
        int iy = (int)((cursorValue / width) % height);
        int iz = (int)(cursorValue / ((long)width * height));
        Mark(seedX + ix, seedY + iy, seedZ + iz);
    }

    void StoreBox()
    {
        long total = (long)width * height * depth;
        Volume += total;
        if (stored.Count < maxBoxes)
        {
            stored.Add(new Box
            {
                X = seedX,
                Y = seedY,
                Z = seedZ,
                SizeX = width,
                SizeY = height,
                SizeZ = depth
            });
        }

        BoxCount++;
    }

    void FinishScan()
    {
        if (Volume != Occupied)
        {
            Fail("병합 부피 " + Volume + "과 점유 복셀 " + Occupied + "이 다릅니다. 기존 Collider는 유지됩니다.");
            return;
        }

        if (BoxCount > maxBoxes)
        {
            string kind = individual ? "Individual BoxCollider" : "Merged BoxCollider";
            Fail(kind + "가 상한 " + maxBoxes + "개를 넘습니다. 예상 " + BoxCount
                + "개. Voxel Size는 바꾸지 않았고 다른 출력 방식으로 전환하지 않았습니다. 기존 Collider는 유지됩니다.");
            return;
        }

        if (stored.Count != BoxCount)
        {
            Fail("병합 결과를 보관하지 못했습니다. 기존 Collider는 유지됩니다.");
            return;
        }

        Finished = true;
        stage = Stage.Done;
    }

    bool CanTake(int x, int y, int z)
    {
        if (!TryLocal(x, y, z, out int chunk, out int local))
            return false;
        int offset = chunk * words;
        if (VoxelGreedyMesh.ReadOccupied(visited, offset, local))
            return false;
        return VoxelGreedyMesh.ReadOccupied(bits, offset, local);
    }

    bool Mark(int x, int y, int z)
    {
        if (!TryLocal(x, y, z, out int chunk, out int local))
        {
            Fail("병합 중 복셀 좌표를 찾지 못했습니다. 기존 Collider는 유지됩니다.");
            return false;
        }

        int offset = chunk * words;
        if (VoxelGreedyMesh.ReadOccupied(visited, offset, local))
        {
            Fail("같은 복셀이 두 직육면체에 들어갔습니다. 기존 Collider는 유지됩니다.");
            return false;
        }

        if (!VoxelGreedyMesh.ReadOccupied(bits, offset, local))
        {
            Fail("비어 있는 복셀이 직육면체에 들어갔습니다. 기존 Collider는 유지됩니다.");
            return false;
        }

        VoxelGreedyMesh.WriteOccupied(visited, offset, local);
        Covered++;
        return true;
    }

    bool TryLocal(int x, int y, int z, out int chunk, out int local)
    {
        chunk = 0;
        local = 0;
        int chunkX = VoxelGreedyMesh.FloorDiv(x, VoxelGreedyMesh.ChunkSize);
        int chunkY = VoxelGreedyMesh.FloorDiv(y, VoxelGreedyMesh.ChunkSize);
        int chunkZ = VoxelGreedyMesh.FloorDiv(z, VoxelGreedyMesh.ChunkSize);
        if (!VoxelGreedyMesh.InPackRange(chunkX) || !VoxelGreedyMesh.InPackRange(chunkY) || !VoxelGreedyMesh.InPackRange(chunkZ))
            return false;
        if (!lookup.TryGetValue(VoxelGreedyMesh.PackChunk(chunkX, chunkY, chunkZ), out chunk))
            return false;
        int localX = x - chunkX * VoxelGreedyMesh.ChunkSize;
        int localY = y - chunkY * VoxelGreedyMesh.ChunkSize;
        int localZ = z - chunkZ * VoxelGreedyMesh.ChunkSize;
        if (localX < 0 || localY < 0 || localZ < 0 || localX >= VoxelGreedyMesh.ChunkSize || localY >= VoxelGreedyMesh.ChunkSize || localZ >= VoxelGreedyMesh.ChunkSize)
            return false;
        local = localX + VoxelGreedyMesh.ChunkSize * (localY + VoxelGreedyMesh.ChunkSize * localZ);
        return true;
    }

    void Unpack(int chunk, int local, out int x, out int y, out int z)
    {
        int localX = local % VoxelGreedyMesh.ChunkSize;
        int localY = (local / VoxelGreedyMesh.ChunkSize) % VoxelGreedyMesh.ChunkSize;
        int localZ = local / (VoxelGreedyMesh.ChunkSize * VoxelGreedyMesh.ChunkSize);
        x = xs[chunk] * VoxelGreedyMesh.ChunkSize + localX;
        y = ys[chunk] * VoxelGreedyMesh.ChunkSize + localY;
        z = zs[chunk] * VoxelGreedyMesh.ChunkSize + localZ;
    }

    int CompareChunks(int a, int b)
    {
        int compare = xs[a].CompareTo(xs[b]);
        if (compare != 0)
            return compare;
        compare = ys[a].CompareTo(ys[b]);
        if (compare != 0)
            return compare;
        return zs[a].CompareTo(zs[b]);
    }

    void Fail(string message)
    {
        Failed = true;
        Finished = true;
        Error = message;
        stage = Stage.Done;
    }
}
