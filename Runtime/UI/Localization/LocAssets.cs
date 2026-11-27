using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityTools.Localization
{
    /// <summary>인스펙터에서 번역 키를 목록으로 고르게 한다(문자열 칸에 붙인다).</summary>
    public class LocKeyAttribute : PropertyAttribute { }

    /// <summary>언어 하나에 쓸 자산(그림·소리). 목록에 없는 언어는 원래 자산을 쓴다.</summary>
    [Serializable]
    public class LocAsset<T> where T : UnityEngine.Object
    {
        [Tooltip("언어 코드 — ko, en, ja …")]
        public string language;

        public T asset;

        public static T Pick(IEnumerable<LocAsset<T>> list, string language, T original)
        {
            if (list == null) return original;

            foreach (var entry in list)
                if (entry != null && entry.asset != null &&
                    string.Equals(entry.language, language, StringComparison.OrdinalIgnoreCase))
                    return entry.asset;

            return original;
        }
    }

    [Serializable] public class LocSprite : LocAsset<Sprite> { }

#if AUDIO_PRESENT
    [Serializable] public class LocClip : LocAsset<AudioClip> { }
#endif
}
