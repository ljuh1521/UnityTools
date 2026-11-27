#if AUDIO_PRESENT
using System.Collections.Generic;
using UnityEngine;

namespace UnityTools.Localization
{
    /// <summary>같은 오브젝트의 소리를 언어마다 바꾼다(성우 대사 등). 목록에 없는 언어는 원래 소리를 쓴다.</summary>
    [RequireComponent(typeof(AudioSource))]
    public class LocAudio : MonoBehaviour
    {
        public List<LocClip> clips = new();

        // 복제(Instantiate)에도 따라가게 저장한다 — 바꾼 뒤에 복제하면 원래 소리를 잃는다.
        [SerializeField, HideInInspector] private AudioClip original;
        [SerializeField, HideInInspector] private bool captured;

        private AudioSource _source;

        private void OnEnable()
        {
            _source = GetComponent<AudioSource>();
            if (!captured)
            {
                original = _source.clip;
                captured = true;
            }

            Loc.Changed += Refresh;
            Refresh();
        }

        private void OnDisable() => Loc.Changed -= Refresh;

        private void Refresh()
        {
            if (_source == null) return;

            var clip = LocAsset<AudioClip>.Pick(clips, Loc.Current, original);
            if (_source.clip == clip) return;

            bool playing = _source.isPlaying;
            _source.clip = clip;
            if (playing) _source.Play();
        }
    }
}
#endif
