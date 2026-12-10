using UnityEngine;

namespace GsPhysicsToolkit.Physics
{
    public class VoxelBoxPart : MonoBehaviour
    {
        public string generationId;
        public int index;
        public int minX;
        public int minY;
        public int minZ;
        public int sizeX;
        public int sizeY;
        public int sizeZ;
        public bool individual;
        public Vector3 bakedLocalPosition;
        public Quaternion bakedLocalRotation;
        public Vector3 bakedLocalScale;
        public Vector3 bakedCenter;
        public Vector3 bakedSize;
        public bool bakedColliderEnabled;
        public bool bakedActive;
    }
}
