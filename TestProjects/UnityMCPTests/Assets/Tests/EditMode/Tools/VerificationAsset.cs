using System;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
    // A persisted ScriptableObject needs a matching MonoScript file to survive import/reload.
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public class VerificationAsset : ScriptableObject
    {
        public UnityEngine.Object reference;
        public int[] values = Array.Empty<int>();
        internal static Action<VerificationAsset> Validated;

        private void OnValidate() => Validated?.Invoke(this);

        public int number;
        public string text;
        public VerificationChoice choice;
        public AnimationCurve curve;
    }
}
