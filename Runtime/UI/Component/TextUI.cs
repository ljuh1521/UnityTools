using TMPro;
using UnityEngine;
using UnityTools.Localization;

namespace UnityTools.UI
{
    public class TextUI : ElementUI
    {
        [Space(10)]
        [SerializeField] private TextMeshProUGUI text;

        [Tooltip("번역 키. 넣으면 실행 중에 지금 언어의 글로 바뀌고, 언어를 바꾸면 다시 그린다.")]
        [SerializeField, LocKey] private string key;

        private object[] _args;

        /// <summary>글을 직접 넣으면 번역 키를 놓는다 — 언어를 바꿔도 넣은 글이 그대로 남는다.</summary>
        public string Text
        {
            get => text.text;
            set
            {
                key = null;
                _args = null;
                text.text = value;
            }
        }

        public string Key => key;

        /// <summary>번역 키를 바꿔 끼운다. 숫자 자리(<c>{0}</c>)에 넣을 값도 같이 주면 언어를 바꿔도 유지된다.</summary>
        public void SetKey(string newKey, params object[] args)
        {
            key = newKey;
            _args = args;
            ApplyKey();
        }

        protected override void OnEnable()
        {
            base.OnEnable();

            if (!Application.isPlaying) return;

            Loc.Changed += ApplyKey;
            ApplyKey();
        }

        protected override void OnDisable()
        {
            base.OnDisable();
            Loc.Changed -= ApplyKey;
        }

        private void ApplyKey()
        {
            if (string.IsNullOrEmpty(key) || text == null) return;

            text.text = Loc.Get(key, _args);
        }
        public Color Color
        {
            get => text.color;
            set => text.color = value;
        }
        public float FontSize
        {
            get => text.fontSize;
            set => text.fontSize = value;
        }
        public float FontSizeMin
        {
            get => text.fontSizeMin;
            set => text.fontSizeMin = value;
        }
        public float FontSizeMax
        {
            get => text.fontSizeMax;
            set => text.fontSizeMax = value;
        }

        /// <summary>살 수 있으면 흰색, 모자라면 빨간색. 판단은 부르는 쪽에서 한다(<see cref="BattleTextTool"/>).</summary>
        public void SetPayAbleColor(bool isAble)
        {
            Color = isAble ? Color.white : Color.red;
        }
    }
}
