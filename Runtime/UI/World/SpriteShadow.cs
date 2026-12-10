using UnityEngine;

namespace UnityTools.World
{
    /// <summary>
    /// 월드(SpriteRenderer) 그림에 그림자를 단다 — UI 의 ShadowUI 와 같은 일을 월드 그림에 한다. 그림자 프리팹
    /// <c>World/SpriteShadow</c>(그림자 Shadow · 판 Image)의 맨 위에 붙고, 판의 그림·크기·9분할·뒤집기·그리는 순서를
    /// 그림자가 그대로 따라 한다.
    ///
    /// <para>그림자 거리는 이 부품 안의 월드 픽셀(100픽셀 = 1)이다 — 판 그림을 줄이거나 키워도 거리는 그대로다(ShadowUI 의
    /// 캔버스 픽셀과 같은 뜻). 기본값은 ShadowUI 와 한 곳(<see cref="DefaultOffset"/>·<see cref="DefaultColor"/>)을 같이 쓴다.</para>
    ///
    /// <para>SpriteRenderer 는 색을 그림 색에 곱한다 — 기본(검정)은 그림 색과 상관없이 검정 그림자가 되지만, 검정이 아닌 색은
    /// 판 그림 색과 섞인다(ShadowUI 는 실루엣 셰이더로 모양만 쓴다).</para>
    /// </summary>
    [ExecuteAlways]
    public class SpriteShadow : MonoBehaviour
    {
        public static readonly Vector2 DefaultOffset = new(0f, -5f);
        public static readonly Color DefaultColor = new(0f, 0f, 0f, 0.5f);

        // 월드 그림 기준 — 100픽셀 = 1. 판 배율을 곱하면 줄여 그린 9분할 판에서 그림자가 테두리에 묻힌다.
        private const float WorldPixelsPerUnit = 100f;

        public SpriteRenderer image;
        public SpriteRenderer shadow;

        [Tooltip("월드 픽셀 단위(100 = 1). 아래로 내리려면 y 를 음수로.")]
        public Vector2 shadowOffset = DefaultOffset;
        public Color shadowColor = DefaultColor;
        public bool shadowEnabled = true;

        private void OnEnable() => Apply();

#if UNITY_EDITOR
        // OnValidate 안에서 그림을 바꾸면 SpriteRenderer 가 "그 안에선 SendMessage 를 못 부른다" 경고를 낸다 — 한 박자 뒤에 맞춘다.
        private void OnValidate() => UnityEditor.EditorApplication.delayCall += () => { if (this != null) Apply(); };
#endif

        /// <summary>그림자를 켜고 끈다. 색·거리는 그대로 두었다가 다시 켜면 돌아온다.</summary>
        public void SetShadowEnabled(bool enabled)
        {
            shadowEnabled = enabled;
            Apply();
        }

        /// <summary>판을 코드로 바꿨으면(그림·크기 등) 부른다. 같은 판에 붙은 SpriteSwitch·LocSpriteRenderer 는 스스로 부른다.</summary>
        public void Apply()
        {
            if (image == null || shadow == null) return;

            shadow.enabled = shadowEnabled && image.enabled;
            shadow.sprite = image.sprite;
            shadow.drawMode = image.drawMode;
            if (image.drawMode != SpriteDrawMode.Simple) shadow.size = image.size;
            shadow.flipX = image.flipX;
            shadow.flipY = image.flipY;
            shadow.color = shadowColor;
            shadow.sortingLayerID = image.sortingLayerID;
            shadow.sortingOrder = image.sortingOrder - 1;

            var imageTransform = image.transform;
            var shadowTransform = shadow.transform;
            shadowTransform.localPosition = imageTransform.localPosition + (Vector3)(shadowOffset / WorldPixelsPerUnit);
            shadowTransform.localRotation = imageTransform.localRotation;
            shadowTransform.localScale = imageTransform.localScale;
        }

        /// <summary>이 판(SpriteRenderer)을 그리는 그림자가 있으면 다시 맞춘다 — 판 그림을 바꾸는 부품이 부른다.</summary>
        internal static void Refresh(SpriteRenderer image)
        {
            if (image == null) return;

            foreach (var shadow in image.GetComponentsInParent<SpriteShadow>(true))
                if (shadow.image == image) shadow.Apply();
        }
    }
}
