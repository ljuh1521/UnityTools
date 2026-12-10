using System.Collections.Generic;
using UnityEngine;
using UnityTools.World;

namespace UnityTools.Localization
{
    /// <summary>
    /// 같은 오브젝트의 월드 그림(SpriteRenderer)을 언어마다 바꾼다 — UI 의 ImageUI 「Language Sprites」 월드판. 목록에 없는
    /// 언어는 원래 그림을 쓴다. 같은 판에 그림자(<see cref="SpriteShadow"/>)가 있으면 그림자도 따라 바뀐다.
    /// <see cref="SpriteSwitch"/> 와 한 판에 같이 붙이지 않는다 — 둘 다 그림을 정해 나중에 돈 쪽이 이긴다.
    /// </summary>
    [RequireComponent(typeof(SpriteRenderer))]
    public class LocSpriteRenderer : MonoBehaviour
    {
        public List<LocSprite> sprites = new();

        // 복제(Instantiate)에도 따라가게 저장한다 — 바꾼 뒤에 복제하면 원래 그림을 잃는다.
        [SerializeField, HideInInspector] private Sprite original;
        [SerializeField, HideInInspector] private bool captured;

        private SpriteRenderer _renderer;

        private void OnEnable()
        {
            _renderer = GetComponent<SpriteRenderer>();
            if (_renderer == null) return;

            if (!captured)
            {
                original = _renderer.sprite;
                captured = true;
            }

            Loc.Changed += Refresh;
            Refresh();
        }

        private void OnDisable() => Loc.Changed -= Refresh;

        private void Refresh()
        {
            if (_renderer == null) return;

            var sprite = LocAsset<Sprite>.Pick(sprites, Loc.Current, original);
            if (_renderer.sprite == sprite) return;

            _renderer.sprite = sprite;
            SpriteShadow.Refresh(_renderer);
        }
    }
}
