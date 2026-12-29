using UnityEngine;

namespace MCPForUnityTests.Editor.Tools.Fixtures
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public class PrefabPreviewLifecycleProbe : MonoBehaviour
    {
        public static bool DriftOnEdit;
        public Transform Reference;
        public int[] Values = new int[0];

        public Transform DrivenReference
        {
            get => Reference;
            set
            {
                Reference = value;
                if (DriftOnEdit && transform is RectTransform rect)
                    rect.anchoredPosition = new Vector2(777, 888);
            }
        }
    }
}
