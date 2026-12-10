using UnityEngine;

namespace UnityTools.World
{
    /// <summary>
    /// 월드 그림(SpriteRenderer) 하나를 bool 값 하나로 두 그림 중 하나로 바꾼다 — UI 의 ImageSwitchUI 월드판. 도달/잠김,
    /// 성공/실패처럼 「상태 하나 = 그림 하나」인 월드 판에 붙인다. 같은 판에 그림자(<see cref="SpriteShadow"/>)가 있으면
    /// 그림자도 따라 바뀐다.
    /// </summary>
    [ExecuteAlways]
    [RequireComponent(typeof(SpriteRenderer))]
    public class SpriteSwitch : MonoBehaviour
    {
        public bool state;
        public Sprite trueSprite;
        public Sprite falseSprite;

        private SpriteRenderer _renderer;

        public SpriteRenderer Renderer => _renderer != null ? _renderer : _renderer = GetComponent<SpriteRenderer>();

        private void OnEnable() => Apply();

#if UNITY_EDITOR
        // OnValidate 안에서 그림을 바꾸면 SpriteRenderer 가 경고를 낸다 — 한 박자 뒤에 맞춘다.
        private void OnValidate() => UnityEditor.EditorApplication.delayCall += () => { if (this != null) Apply(); };
#endif

        public void SetState(bool value)
        {
            state = value;
            Apply();
        }

        private void Apply()
        {
            var target = Renderer;
            if (target == null) return;

            target.sprite = state ? trueSprite : falseSprite;
            SpriteShadow.Refresh(target);
        }
    }
}
