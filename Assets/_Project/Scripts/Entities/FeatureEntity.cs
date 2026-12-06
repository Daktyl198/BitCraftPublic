using System;
using UnityEngine;

namespace BitCraft
{
    public class FeatureEntity : MonoBehaviour, IEntity
    {
        public ulong EntityId { get; set; }
        public event Action OnDepleteAnimationDone;

        /// <summary>
        /// When true, the VEM won't instantly destroy this resource when it gets depleted. It instead gets handed over to FeatureDestroyAnimator
        /// </summary>
        public bool KeepAliveDuringDeplete { get; set; }

        public void InvokeDepleteAnimationDone()
        {
            OnDepleteAnimationDone?.Invoke();
        }
    }

    /// <summary>
    /// Lightweight IEntity proxy attached to instanced feature collider roots so
    /// HexCoordinates.FromCollider resolves multi-tile resources without spawning the visual model.
    /// </summary>
    public sealed class FeatureProxyEntity : MonoBehaviour, IEntity
    {
        public ulong EntityId { get; set; }
    }
}