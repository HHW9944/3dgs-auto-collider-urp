using UnityEngine;

[AddComponentMenu("")]
public sealed class CollisionDebugRelay : MonoBehaviour
{
    CollisionDebugMode owner;

    public void Bind(CollisionDebugMode mode)
    {
        owner = mode;
        hideFlags = HideFlags.HideInInspector;
    }

    void OnCollisionEnter(Collision collision)
    {
        if (owner == null)
            return;

        owner.HandleCollisionEnter(TrackedBody(), collision);
    }

    void OnCollisionStay(Collision collision)
    {
        if (owner != null)
            owner.NoteCollision(TrackedBody(), collision, false);
    }

    void OnCollisionExit(Collision collision)
    {
        if (owner != null)
            owner.NoteCollision(TrackedBody(), collision, true);
    }

    Rigidbody TrackedBody()
    {
        Rigidbody body = GetComponent<Rigidbody>();
        if (body == null)
            body = GetComponentInParent<Rigidbody>();
        return body;
    }
}
