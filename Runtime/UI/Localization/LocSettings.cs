using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace UnityTools.Localization
{
    /// <summary>
    /// 번역 설정 한 벌 — 언어 목록과 번역 묶음(CSV)을 담는다. <c>Resources/LocSettings</c> 이름으로 두면 게임이
    /// 켜질 때 찾아 쓴다(<see cref="Loc"/>). 번역 창(<c>Tools/유니티 툴즈/번역</c>)이 만들고 고친다.
    /// </summary>
    [CreateAssetMenu(menuName = "Unity Tools/Localization Settings", fileName = ResourceName)]
    public class LocSettings : ScriptableObject
    {
        public const string ResourceName = "LocSettings";

        [Tooltip("CSV 의 언어 열 순서와 같다. 첫 줄 열 이름이 각 언어의 코드다.")]
        public List<LocLanguage> languages = new();

        [Tooltip("글을 처음 쓰는 언어. 길이 비교와 번역의 기준이 된다.")]
        public string sourceLanguage = "ko";

        [Tooltip("번역이 빈 칸일 때 대신 보여 줄 언어.")]
        public string fallbackLanguage = "en";

        public List<LocTable> tables = new();

        [Tooltip("언어마다 예비 글꼴 순서를 바꿀 기본 글꼴. 비워 두면 글꼴을 건드리지 않는다.")]
        public List<TMP_FontAsset> baseFonts = new();

        [Tooltip("앱 이름 번역 키. 비우면 빌드 때 앱 이름을 언어별로 바꾸지 않는다.")]
        public string appNameKey = "";

        public LocLanguage Find(string code)
        {
            foreach (var language in languages)
                if (string.Equals(language.code, code, StringComparison.OrdinalIgnoreCase)) return language;

            return null;
        }
    }

    [Serializable]
    public class LocLanguage
    {
        [Tooltip("CSV 열 이름이 되는 표준 코드 — ko, en, ja, zh-Hans …")]
        public string code;

        [Tooltip("언어 고르는 화면에 보일 그 언어 자신의 이름 — 한국어, English, 日本語 …")]
        public string displayName;

        [Tooltip("이 언어를 고를 때 기본 글꼴 뒤에 붙일 예비 글꼴(앞일수록 먼저 쓴다).")]
        public List<TMP_FontAsset> fonts = new();
    }

    [Serializable]
    public class LocTable
    {
        public TextAsset csv;

        [Tooltip("켜면 이 묶음에서 이름 줄(키)과 설명 줄(키.Desc)이 짝으로 다 있는지 검사한다.")]
        public bool pairCheck;

        [Tooltip("이 묶음 줄의 '길어도 됨' 기본값. 줄마다 따로 적으면 그쪽이 이긴다.")]
        public bool longByDefault;
    }
}
