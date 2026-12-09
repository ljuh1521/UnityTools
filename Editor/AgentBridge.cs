using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

// UnityEditor에도 PackageInfo가 따로 있어 그냥 쓰면 모호하다.
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace UnityTools.Editor
{
    /// <summary>
    /// 에디터 밖에서 넣은 명령을 받아 실행하고 결과를 파일로 돌려준다.
    ///
    /// 코드를 고치는 쪽(작업자)이 결과를 직접 확인하려면 <b>메뉴 실행 → 콘솔 확인 → 그림 확인</b>이
    /// 필요한데, 이건 전부 에디터 안에서만 된다. 그래서 사람이 매번 메뉴를 눌러주고 화면을 옮겨 적어야 했다.
    /// 이 브릿지를 놓으면 그 왕복이 사라진다 — 명령을 파일로 넣으면 에디터가 알아서 돌리고,
    /// 콘솔 로그와 미리보기 그림을 파일로 남긴다.
    ///
    /// <b>기본은 꺼져 있다.</b> Tools/유니티 툴즈/에이전트 브릿지 로 켜고 끈다 —
    /// 파일로 메뉴를 실행하는 기능이라 모르는 새 돌아가면 안 된다.
    ///
    /// 주고받는 파일(전부 git 무시 폴더):
    ///   Logs/Agent/request.txt   넣을 명령. 한 줄에 하나.
    ///   Logs/Agent/response.txt  실행 결과와 그동안의 콘솔 로그.
    ///   Logs/Agent/requests/&lt;이름&gt;.txt   여러 세션이 함께 쓸 때 넣는 줄. 먼저 들어온 것부터 하나씩 돈다.
    ///   Logs/Agent/responses/&lt;이름&gt;.txt  배치 이름(id 줄, 없으면 파일 이름)별 응답. 하루 지나면 지운다.
    ///   Logs/Agent/status.txt    살아 있는지 알리는 시각(켜져 있을 때만 갱신).
    ///                            메뉴로 끄면 "off 시각"으로 바뀐다 — 시각이 멈춘 게 꺼서인지
    ///                            에디터가 막혀서인지 밖에서 가를 수 있게. 켜면 바로 시각으로 덮인다.
    ///                            둘째 줄부터 에디터 상태(play·play-by·compiling·importing·batch·열린 씬·프리팹·
    ///                            기다리는 배치 수·플레이를 켠 세션).
    ///   Logs/Agent/blocked.txt   에디터가 멈춘 동안 그 순간 떠 있는 창(<see cref="StallWatch"/>).
    ///
    /// 명령:
    ///   refresh              에셋 다시 읽기(코드를 고쳤으면 이걸로 컴파일시킨다).
    ///                        컴파일이 실제로 걸렸는지 다음 줄에 보고한다.
    ///   recompile            변경 감지를 건너뛰고 컴파일을 직접 요청한다(느리다).
    ///                        refresh가 "컴파일이 안 걸렸습니다"라고 했는데 고친 게 분명할 때 쓴다.
    ///   menu &lt;메뉴 경로&gt;      메뉴 항목 실행
    ///   call &lt;네임스페이스.타입.메서드&gt; [문자열]  메뉴에 없는 생성기·검사를 직접 호출(정적)
    ///   capture &lt;에셋 경로&gt;   프리팹을 렌더해 Logs/UIPreview에 저장
    ///   play / stop          플레이 모드 시작·정지. refresh·recompile 은 <b>브릿지 play 로 켠 플레이만</b>
    ///                        스스로 끈다 — 사람이 켠 플레이면 "!! 실행 안 함"을 남기고 배치를 거둔다.
    ///                        이미 사람이 플레이 중일 때의 play 도 같다. stop 은 적힌 대로 끈다.
    ///   wait &lt;초&gt;            다음 명령까지 기다린다(로딩·연출을 넘길 때)
    ///   shot &lt;이름&gt;          지금 게임 화면을 Logs/PlayCapture에 저장(플레이 모드 전용)
    ///   keep-scenes          이 배치가 바꾼 열린 씬 배치를 그대로 둔다. 없으면 끝날 때 받았을 때대로 되돌린다
    ///                        (<see cref="RestoreScenes"/>).
    ///   tap · drag · ui      플레이 화면 누르기·끌기·UI 목록(uGUI 가 있을 때, UnityTools.Editor.UI 의 BridgeScreen).
    ///
    /// 프로젝트·선택 패키지가 <see cref="Register"/>로 명령을 더 붙일 수 있다.
    /// </summary>
    [InitializeOnLoad]
    public static class AgentBridge
    {
        // ── 상태를 어디에 두나 ──────────────────────────────────────────────────────
        //
        // **진행 상태(남은 명령·기다림·컴파일 감시·배치 이름·콘솔 수집)는 SessionState 에 둔다.**
        // 이 편집기 하나 안에서만 살고, 도메인 리로드(refresh·play)는 넘긴다. 예전에는 EditorPrefs 에
        // 뒀는데 그건 **컴퓨터 전체에 한 벌**이라, DefenceR 과 SDK Host 처럼 편집기 둘을 같이 켜면
        // 한쪽이 배치를 끝내며 다른 쪽 콘솔 수집을 끄거나 남의 컴파일 감시를 지울 수 있었다. 기다림
        // 마감 시각도 편집기마다 다른 시계 기준인데 서로 비교됐다(2026-10-07 코드 검토).
        // 대신 편집기를 껐다 켜면 하던 배치는 사라진다 — 새 편집기가 옛 배치를 이어받는 것보다 낫다.
        //
        // **켜고 끄는 스위치만 EditorPrefs 에, 프로젝트마다 따로 둔다** — 편집기를 껐다 켜도 남아야 하고,
        // 한 프로젝트에서 켰다고 다른 프로젝트에서도 켜지면 안 된다.
        private const string EnabledKey = "UnityTools.AgentBridge.Enabled";
        private const string PendingKey = "UnityTools.AgentBridge.Pending";
        private const string WaitKey = "UnityTools.AgentBridge.WaitUntil";

        // refresh·recompile이 컴파일을 실제로 걸었는지 세는 자리. 도메인 리로드를 넘겨야 해서 SessionState에 둔다.
        private const string WatchKey = "UnityTools.AgentBridge.WatchCompile";
        private const string CompiledKey = "UnityTools.AgentBridge.CompiledCount";
        private const string SeenKey = "UnityTools.AgentBridge.CompileSeen";
        private const string IdKey = "UnityTools.AgentBridge.BatchId";
        private const string DeadlineKey = "UnityTools.AgentBridge.CompileDeadline";
        private const string ActiveKey = "UnityTools.AgentBridge.BatchActive";
        private const string PlayOwnedKey = "UnityTools.AgentBridge.PlayOwned";
        private const string PlayEnteredKey = "UnityTools.AgentBridge.PlayEntered";
        private const string PlayRequestedKey = "UnityTools.AgentBridge.PlayRequested";
        private const string ScenesAtStartKey = "UnityTools.AgentBridge.ScenesAtStart";
        private const string ScenesMovedKey = "UnityTools.AgentBridge.ScenesMovedTo";
        private const string ScenesMovedInPlayKey = "UnityTools.AgentBridge.ScenesMovedInPlay";
        private const string EditScenesKey = "UnityTools.AgentBridge.EditScenes";
        private const string KeepScenesKey = "UnityTools.AgentBridge.KeepScenes";
        private const string PlayStartSetKey = "UnityTools.AgentBridge.PlayStartSet";
        private const string PlayStartBeforeKey = "UnityTools.AgentBridge.PlayStartBefore";
        private const string PlayCutKey = "UnityTools.AgentBridge.PlayCutByCompile";

        // wait-until: 「무엇을」「언제까지」 기다리는지와, 끝났을 때 다음 구간 머리에 붙일 한 줄.
        private const string UntilKey = "UnityTools.AgentBridge.Until";
        private const string UntilStartKey = "UnityTools.AgentBridge.UntilStart";
        private const string UntilDeadlineKey = "UnityTools.AgentBridge.UntilDeadline";
        private const string UntilHitKey = "UnityTools.AgentBridge.UntilHit";
        private const string UntilResultKey = "UnityTools.AgentBridge.UntilResult";
        private const string UntilInPlayKey = "UnityTools.AgentBridge.UntilInPlay";
        private const string CropKey = "UnityTools.AgentBridge.Crop";
        private const double UntilDefault = 60;
        private const double UntilMax = 600;

        // timescale 로 바꾸기 전 값. 플레이가 끝나면 돌려놓는다(빈 값이면 바꾼 적 없음).
        private const string TimeScaleBeforeKey = "UnityTools.AgentBridge.TimeScaleBefore";
        private const float TimeScaleMax = 100;

        // 플레이 중 스크립트가 바뀌면 유니티 설정(「플레이 중 스크립트 변경」)에 따라 컴파일이 플레이가 끝날 때까지
        // 밀린다. 그동안 isCompiling 이 켜진 채라 브릿지가 아무것도 못 해 15분 넘게 멈췄다(2026-12-03 DefenceR).
        // 설정 값으로 가르지 않고 지켜본다 — 「바로 컴파일하고 계속 플레이」면 이 안에 끝나므로 끊지 않는다.
        private const double CompileInPlayGrace = 10;

        // compile-cut <초> 로 이 배치만 줄인 값(시험용). 0 이면 위 기본값.
        private const string CompileCutKey = "UnityTools.AgentBridge.CompileCut";
        private static double _compileInPlaySince;

        // 컴파일을 부탁한 뒤 유니티가 실제로 시작하기까지 걸리는 시간을 봐 준다. 이만큼은 "안 걸렸다"고
        // 판정하지 않는다 — 시작 전에 판정하면 멀쩡히 도는 컴파일을 무동작으로 잘못 보고한다.
        private const double RefreshGrace = 2;

        // recompile은 요청을 큐에 넣고 나중 틱에서 처리하므로 더 길게 본다.
        private const double RecompileGrace = 15;

        private const string Root = "Logs/Agent";
        private const string RequestFile = Root + "/request.txt";
        private const string ResponseFile = Root + "/response.txt";
        private const string StatusFile = Root + "/status.txt";

        // 여러 세션이 한 에디터에 배치를 넣는 줄. 세션마다 제 이름의 파일을 넣고 제 이름의 응답을 읽는다 —
        // request.txt 하나를 같이 쓰면 앞 배치를 덮고, response.txt 하나를 같이 읽으면 남의 끝을 자기 것으로 읽는다.
        private const string QueueDir = Root + "/requests";
        private const string AnswerDir = Root + "/responses";

        // 쓰는 중인 파일을 반쯤 읽지 않게, 이만큼 손대지 않은 파일만 집는다.
        private const double SettleSeconds = 0.5;
        private const string FromKey = "UnityTools.AgentBridge.BatchFrom";
        private const string SessionKey = "UnityTools.AgentBridge.BatchSession";
        private const string PlaySessionKey = "UnityTools.AgentBridge.PlaySession";

        private const string ShotRoot = "Logs/PlayCapture";

        // 너무 자주 파일을 두드리지 않는다.
        private const double PollSeconds = 0.5;

        private static double _nextPoll;
        // 콘솔은 메모리가 아니라 파일에 쌓는다. 한 배치 안에서도 refresh·play는 도메인 리로드를
        // 일으켜 정적 필드를 날려 버리기 때문이다 — 예전에는 Run 한 번의 범위에서만 받아서
        // **play가 도는 동안 나온 로그를 아무도 못 받았다.** 그 배치의 응답에는 `# 콘솔` 절 자체가
        // 안 붙었고, 그래서 빈 결과가 "경고가 없다"가 아니라 "안 봤다"가 됐다(2026-09-18).
        private const string ConsoleFile = Root + "/console.txt";

        // 플레이가 길면 로그가 끝없이 쌓인다. 이만큼에서 멈추고 끊겼다는 것을 응답에 적는다.
        private const long ConsoleLimit = 256 * 1024;

        /// <summary>
        /// 이 명령은 지금 못 하니 조건이 풀린 뒤 <b>자기부터 다시</b> 돌려야 한다 — 그렇게 표시해 둔 줄.
        /// <see cref="Run"/>이 남은 명령 앞에 도로 붙인다.
        ///
        /// 예전에는 <see cref="Execute"/>가 <see cref="Pending"/>에 직접 끼워 넣었는데, 돌아온 자리에서
        /// Run이 그 값을 남은 명령으로 덮어써서 <b>그 줄이 조용히 사라졌다</b> — 플레이 중에 refresh를
        /// 보내면 플레이만 멈추고 컴파일은 안 되면서 응답은 "완료"로 끝났다(2026-09-18 코드 검토).
        /// </summary>
        private static string _repeatLine;

        /// <summary>이 줄에서 배치를 멈추고 남은 명령을 버린다 — 그 이유는 이미 보고서에 적었다.</summary>
        private static bool _refused;

        /// <summary>추가 명령. 키는 명령 이름, 값은 (인자, 보고서) → 기다려야 하면 true.</summary>
        private static readonly Dictionary<string, Func<string, StringBuilder, bool>> Extra = new();

        /// <summary>
        /// <b>지금 도는 이 코드</b>가 올라온 시각. 정적 생성자는 도메인 리로드마다 다시 도는데,
        /// 리로드는 컴파일 직후에 일어나므로 "이 판이 만들어진 때"의 좋은 대용이다.
        ///
        /// <c>Library/ScriptAssemblies</c>의 DLL 시각을 쓰면 안 된다 — 유니티(Bee)는 내용이
        /// 달라졌을 때만 거기로 복사해서, 다시 컴파일해도 시각이 그대로다(2026-09-15에 그걸
        /// 근거로 틀린 결론을 냈다).
        /// </summary>
        private static readonly DateTime LoadedAt = DateTime.Now;

        static AgentBridge()
        {
            // 에셋 임포트 보조 프로세스도 같은 프로젝트 폴더에서 이 코드를 불러온다 — 명령 파일·상태 파일은 본 에디터만 만진다.
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;

            EditorApplication.update += Poll;
            CompilationPipeline.assemblyCompilationFinished += OnAssemblyCompiled;
            CompilationPipeline.compilationStarted += OnCompilationStarted;

            // 콘솔은 늘 듣고 있는다. 배치가 도는 동안만 실제로 적는다(<see cref="Collect"/>).
            // 도메인 리로드 뒤에도 여기가 다시 돌아 붙으므로 play 중의 로그가 안 빠진다.
            Application.logMessageReceived += Collect;

            // 리로드 직후 첫 Poll 전에 창이 떠도 감시가 돌게 한다.
            StallWatch.Beat(Enabled);

            // 어떤 길로든 플레이가 끝나면 주인 표시도 끝난다(사람이 정지 버튼을 눌러도).
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.EnteredPlayMode) PlayEntered = true;

                // 플레이 중의 씬 목록은 게임이 올린 것이라, 그대로 적으면 사람이 열어 둔 씬이 목록에서 빠져 밖에서 고쳐도
                // 되는 것처럼 보인다. 플레이가 끝나면 유니티가 그 씬을 되살리므로 들어가기 직전 목록을 적는다.
                if (state == PlayModeStateChange.ExitingEditMode) SessionState.SetString(EditScenesKey, OpenAssets());
                if (state == PlayModeStateChange.EnteredEditMode) SessionState.EraseString(EditScenesKey);

                // 아직 플레이 중일 때 되돌린다 — 편집 모드에서 쓰면 프로젝트 설정(TimeManager)에 남는다.
                if (state == PlayModeStateChange.ExitingPlayMode) RestoreTimeScale();

                if (state == PlayModeStateChange.ExitingPlayMode || state == PlayModeStateChange.EnteredEditMode)
                    PlayOwned = false;

                if (state == PlayModeStateChange.EnteredEditMode) RestorePlayStart();
            };
        }

        /// <summary>
        /// 명령을 하나 더 붙인다. 선택 의존(스파인 등)이나 프로젝트 전용 명령을 코어를 고치지 않고 끼우는 자리다.
        /// <c>[InitializeOnLoad]</c> 정적 생성자에서 부른다. 핸들러는 컴파일·시간 대기가 필요하면 true를 돌려준다.
        /// </summary>
        public static void Register(string command, Func<string, StringBuilder, bool> handler)
        {
            if (string.IsNullOrEmpty(command) || handler == null) return;

            Extra[command] = handler;
        }

        /// <summary>
        /// 붙인 명령이 여러 프레임에 걸쳐 일할 때(누르고 떼기·끌기) 다음 명령을 그만큼 미룬다. 핸들러는 이걸 부르고
        /// true 를 돌려준다. 이미 더 긴 기다림이 걸려 있으면 그대로 둔다.
        /// </summary>
        public static void Hold(double seconds)
        {
            WaitUntil = Math.Max(WaitUntil, EditorApplication.timeSinceStartup + Math.Clamp(seconds, 0, 120));
        }

        /// <summary>
        /// 지금 플레이를 이 배치가 건드려도 되는가 — 브릿지 play 로, 같은 세션(<c>session</c> 줄)이 켠 플레이일 때만.
        /// 플레이 중이 아니면 true. 화면을 누르는 명령처럼 남의 플레이를 흔드는 명령이 먼저 묻는다.
        /// </summary>
        public static bool PlayIsMine(out string why)
        {
            why = null;
            if (!EditorApplication.isPlaying) return true;

            if (!PlayOwned)
            {
                why = "플레이 중입니다(브릿지 play 로 켠 게 아님)";
                return false;
            }

            if (PlaySession == BatchSession) return true;

            why = $"다른 세션({(PlaySession.Length == 0 ? "이름 없음" : PlaySession)})이 켠 플레이입니다";
            return false;
        }

        /// <summary><see cref="PlayIsMine"/> 가 false 일 때 배치를 거둔다. 붙인 명령이 부른다.</summary>
        public static void RefuseBatch(StringBuilder report, string why) => Refuse(report, why);

        /// <summary>배치의 <c>session &lt;이름&gt;</c> 줄. 여러 세션이 한 에디터를 쓸 때 플레이를 누가 켰는지 가린다.</summary>
        private static string BatchSession
        {
            get => SessionState.GetString(SessionKey, string.Empty);
            set => SessionState.SetString(SessionKey, value ?? string.Empty);
        }

        /// <summary>브릿지 play 를 넣은 배치의 세션. <see cref="PlayOwned"/> 와 같이 켜지고 같이 꺼진다.</summary>
        private static string PlaySession
        {
            get => SessionState.GetString(PlaySessionKey, string.Empty);
            set => SessionState.SetString(PlaySessionKey, value ?? string.Empty);
        }

        // 선택 의존 어셈블리가 붙이는 명령. 그 의존이 없는 프로젝트에서 「모르는 명령」으로만 나오면 오타와 못 가른다.
        private static readonly Dictionary<string, string> OptionalCommands = new()
        {
            ["tap"] = "uGUI(com.unity.ugui)",
            ["drag"] = "uGUI(com.unity.ugui)",
            ["ui"] = "uGUI(com.unity.ugui)",
            ["spine"] = "spine-unity",
        };

        // 프로젝트 폴더로 구분한다. 같은 컴퓨터의 다른 프로젝트·복제본(ParrelSync 등)과 안 섞인다.
        private static string ProjectEnabledKey =>
            EnabledKey + "." + Path.GetDirectoryName(Application.dataPath)?.Replace('\\', '/');

        private static bool Enabled
        {
            get
            {
                // 프로젝트별로 나누기 전에 켜 둔 사람은 그대로 켜진 채로 둔다 — 안 그러면 판을 올리는
                // 순간 브릿지가 조용히 꺼져, 그걸 쓰던 자동 작업이 영문도 모른 채 멈춘다.
                if (!EditorPrefs.HasKey(ProjectEnabledKey))
                    EditorPrefs.SetBool(ProjectEnabledKey, EditorPrefs.GetBool(EnabledKey, false));

                return EditorPrefs.GetBool(ProjectEnabledKey, false);
            }
            set => EditorPrefs.SetBool(ProjectEnabledKey, value);
        }

        /// <summary>컴파일 때문에 미뤄 둔 명령. 도메인 리로드를 넘겨야 해서 SessionState에 둔다.</summary>
        private static string Pending
        {
            get => SessionState.GetString(PendingKey, string.Empty);
            set => SessionState.SetString(PendingKey, value);
        }

        /// <summary>이 시각까지는 다음 명령을 미룬다. 로딩·연출을 기다릴 때 쓴다.</summary>
        private static double WaitUntil
        {
            get => double.TryParse(SessionState.GetString(WaitKey, "0"),
                NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : 0;
            set => SessionState.SetString(WaitKey, value.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// 컴파일을 걸어 달라고 부탁한 뒤 결과를 보고해야 하는 상태인가.
        /// <c>refresh</c>·<c>recompile</c>이 켜고, 보고하면서 끈다.
        /// </summary>
        private static bool WatchingCompile
        {
            get => SessionState.GetBool(WatchKey, false);
            set => SessionState.SetBool(WatchKey, value);
        }

        /// <summary>지켜보기 시작한 뒤 실제로 다시 만들어진 어셈블리 수.</summary>
        private static int CompiledCount
        {
            get => SessionState.GetInt(CompiledKey, 0);
            set => SessionState.SetInt(CompiledKey, value);
        }

        /// <summary>
        /// 컴파일이 실제로 돌았는가. <b>판정은 이 값으로 한다</b> — 어셈블리 개수로 하면 안 된다.
        ///
        /// 어셈블리별 완료 이벤트(<c>assemblyCompilationFinished</c>)는 유니티가 빌드 캐시로 결과를
        /// 채울 때 안 뜬다. 2026-09-15 DefenceR 실측: Csc가 203개 돌고 어셈블리를 다시 로드했는데도
        /// 개수가 0이었다(로그에는 compile time=2 ms, CacheWrite 다수). 그래서 "돌았는가"는
        /// 전체 컴파일 시작 이벤트와 폴링 중 관측으로 따로 잡는다.
        /// </summary>
        private static bool CompileSeen
        {
            get => SessionState.GetBool(SeenKey, false);
            set => SessionState.SetBool(SeenKey, value);
        }

        /// <summary>
        /// 이번 배치를 부르는 이름. 넣는 쪽이 <c>id &lt;토큰&gt;</c>으로 정하고, 응답의 시작·끝 줄에 되돌려준다.
        ///
        /// 이게 없으면 <c>response.txt</c>가 <c># 완료</c>로 끝난 것을 보고도 <b>그게 방금 보낸 명령의
        /// 것인지 이전 것인지 알 수 없다.</b> 2026-09-17에 그것 때문에 이전 실행 결과를 읽고 잘못
        /// 보고한 일이 세 번 있었다(결과에 특정 단어가 있는지로 우회했는데, 그 단어가 이전 실행에도
        /// 있으면 그대로 속는다).
        /// </summary>
        private static string BatchId
        {
            get => SessionState.GetString(IdKey, string.Empty);
            set => SessionState.SetString(IdKey, value ?? string.Empty);
        }

        /// <summary>
        /// 배치가 도는 중인가. 이 동안에만 콘솔을 적는다 — 배치 밖에서 나는 로그까지 담으면
        /// 다음 배치의 응답에 남의 로그가 섞인다.
        /// </summary>
        private static bool BatchActive
        {
            get => SessionState.GetBool(ActiveKey, false);
            set => SessionState.SetBool(ActiveKey, value);
        }

        /// <summary>
        /// 지금 플레이를 브릿지의 <c>play</c> 명령이 켰는가. 아니면(사람이 재생 버튼을 눌렀거나 다른
        /// 코드가 켰으면) 사람 것으로 보고 멈추지 않는다. 플레이가 끝나면 어떤 길로든 놓는다 — 사람이
        /// 끄고 다시 켜면 사람 것이 된다. status.txt 의 <c>play-by</c> 와 같은 값이고, 전역 훅도 이걸
        /// 읽어 판정하므로 둘의 기준이 같아야 한다.
        ///
        /// 예전에는 refresh 가 플레이 중이면 무조건 멈췄다 — 2026-10-14 DefenceR 에서 사용자가 직접
        /// 하던 플레이를 플레이 시험도 아닌 배치(refresh+menu/call)가 두 번 끊었다.
        /// </summary>
        private static bool PlayOwned
        {
            get => SessionState.GetBool(PlayOwnedKey, false);
            set => SessionState.SetBool(PlayOwnedKey, value);
        }

        /// <summary>브릿지 play 뒤 플레이에 실제로 들어갔는가.</summary>
        private static bool PlayEntered
        {
            get => SessionState.GetBool(PlayEnteredKey, false);
            set => SessionState.SetBool(PlayEnteredKey, value);
        }

        /// <summary>앞 구간이 play 를 걸고 끝났다 — 다음 구간 머리에서 들어갔는지 보고 내린다.</summary>
        private static bool PlayRequested
        {
            get => SessionState.GetBool(PlayRequestedKey, false);
            set => SessionState.SetBool(PlayRequestedKey, value);
        }

        /// <summary>배치를 받았을 때 열려 있던 씬 배치(<see cref="SceneLayout"/>). 플레이 중에 받았으면 빈 값.</summary>
        private static string ScenesAtStart
        {
            get => SessionState.GetString(ScenesAtStartKey, string.Empty);
            set => SessionState.SetString(ScenesAtStartKey, value ?? string.Empty);
        }

        /// <summary>
        /// 이 배치의 명령이 마지막으로 씬 배치를 바꾼 뒤의 배치. 바꾼 적 없으면 빈 값. 명령 하나를 도는 동안
        /// 바뀐 것만 센다 — 기다리는 사이에 사람이 바꾼 것까지 되돌리면 안 된다.
        /// </summary>
        private static string ScenesMovedTo
        {
            get => SessionState.GetString(ScenesMovedKey, string.Empty);
            set => SessionState.SetString(ScenesMovedKey, value ?? string.Empty);
        }

        /// <summary>플레이를 낀 명령이라 씬을 바꿨는지 비교하지 못했다.</summary>
        private static bool ScenesMovedInPlay
        {
            get => SessionState.GetBool(ScenesMovedInPlayKey, false);
            set => SessionState.SetBool(ScenesMovedInPlayKey, value);
        }

        /// <summary>배치가 <c>keep-scenes</c>로 바꾼 씬 배치를 남겨 달라고 했다(사람에게 씬을 열어 보여 줄 때).</summary>
        private static bool KeepScenes
        {
            get => SessionState.GetBool(KeepScenesKey, false);
            set => SessionState.SetBool(KeepScenesKey, value);
        }

        /// <summary><c>play &lt;씬&gt;</c>이 플레이 시작 씬을 바꿔 두었다 — 플레이가 끝나면 <see cref="PlayStartBefore"/>로 돌린다.</summary>
        private static bool PlayStartSet
        {
            get => SessionState.GetBool(PlayStartSetKey, false);
            set => SessionState.SetBool(PlayStartSetKey, value);
        }

        /// <summary>바꾸기 전 플레이 시작 씬 경로. 빈 값이면 따로 정해 둔 게 없었다(열린 씬에서 시작).</summary>
        private static string PlayStartBefore
        {
            get => SessionState.GetString(PlayStartBeforeKey, string.Empty);
            set => SessionState.SetString(PlayStartBeforeKey, value ?? string.Empty);
        }

        private static void RestorePlayStart()
        {
            if (!PlayStartSet) return;

            PlayStartSet = false;
            EditorSceneManager.playModeStartScene = PlayStartBefore.Length == 0
                ? null
                : AssetDatabase.LoadAssetAtPath<SceneAsset>(PlayStartBefore);
        }

        /// <summary>이 시각까지는 "컴파일이 안 걸렸다"고 판정하지 않는다.</summary>
        private static double CompileDeadline
        {
            get => double.TryParse(SessionState.GetString(DeadlineKey, "0"),
                NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : 0;
            set => SessionState.SetString(DeadlineKey, value.ToString(CultureInfo.InvariantCulture));
        }

        private const string ToggleMenu = UnityToolsMenu.Root + "에이전트 브릿지";

        [MenuItem(ToggleMenu, false, 80)]
        private static void Toggle()
        {
            Enabled = !Enabled;
            Pending = string.Empty;
            // 버린 배치의 이름이 남으면 나중에 난 컴파일 오류가 그 이름으로 「완료」를 써서, 기다리던 쪽이 끝난 줄 안다.
            BatchId = string.Empty;
            BatchSession = string.Empty;
            _repeatLine = null;
            PlayOwned = false;
            PlayRequested = false;
            PlayCut = false;
            Until = string.Empty;
            UntilResult = string.Empty;
            _crop = null;
            SessionState.EraseFloat(CompileCutKey);

            // 미뤄 둔 명령을 버리면 그 명령이 켜 둔 컴파일 감시와 콘솔 수집도 같이 버려야 한다.
            ClearWatch();
            BatchActive = false;

            if (!Enabled)
            {
                // 끄면 갱신만 멈춰서, 밖에서는 에디터가 큰 임포트로 막힌 것과 구분이 안 됐다.
                WriteStatus("off ");
                Debug.Log("[에이전트 브릿지] 껐습니다.");
                return;
            }

            // 다음 Poll 까지 기다리지 않고 바로 덮는다 — 옛 꺼짐 표시가 잠깐이라도 남지 않게.
            WriteStatus();

            Debug.Log($"[에이전트 브릿지] 켰습니다. {RequestFile}에 명령을 넣으면 실행하고 " +
                      $"{ResponseFile}에 결과를 남깁니다.");
        }

        [MenuItem(ToggleMenu, true)]
        private static bool ToggleCheck()
        {
            Menu.SetChecked(ToggleMenu, Enabled);

            return true;
        }

        private static void Poll()
        {
            bool enabled = Enabled;

            // 이 줄은 관문(0.5초) 앞에 둔다 — 깨어 있는 매 순간을 감시가 알아야 멈춤을 늦지 않게 가른다.
            StallWatch.Beat(enabled);

            if (!enabled) return;
            if (EditorApplication.timeSinceStartup < _nextPoll) return;

            _nextPoll = EditorApplication.timeSinceStartup + PollSeconds;

            // play 가 플레이에 못 들어가면(컴파일 오류 등) 플레이 이벤트가 안 올 수 있어 주인 표시가 남는다 —
            // 그러면 나중에 사람이 켠 플레이가 에이전트 것으로 찍혀 끊긴다(2026-10-14 리뷰). 이벤트를 믿지
            // 않고, 안정된 편집 모드면 주인이 없는 것으로 한다.
            if (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                PlayOwned = false;
                RestorePlayStart();

                // 플레이가 끝날 때 못 되돌렸으면(이벤트를 놓침) 편집 모드에서 쓰지 않고 기록만 버린다.
                SessionState.EraseString(TimeScaleBeforeKey);
            }

            // 깨어난 것 자체를 먼저 적는다. 아래 관문 뒤에 적으면 컴파일·임포트가 길어질 때
            // 갱신이 멈춰 밖에서는 브릿지가 죽은 것처럼 보인다 — 실제로 그렇게 헷갈렸다.
            WriteStatus();

            // 컴파일·임포트·플레이 전환 중에는 명령을 돌리면 안 된다. 끝나면 다음 차례에 이어서 한다.
            // 지나는 길에 컴파일을 봤다는 사실을 남긴다 — 이벤트가 캐시 경로에서 안 뜨는 경우의 보루다.
            if (EditorApplication.isCompiling)
            {
                if (WatchingCompile) CompileSeen = true;

                StopIfCompileWaitsForPlay();
                return;
            }

            _compileInPlaySince = 0;

            if (EditorApplication.isUpdating) return;
            if (EditorApplication.isPlayingOrWillChangePlaymode != EditorApplication.isPlaying) return;

            // 기다리는 중이면 아직 손대지 않는다.
            if (EditorApplication.timeSinceStartup < WaitUntil) return;
            if (Until.Length > 0 && !UntilDone()) return;

            // 컴파일을 부탁해 놓고 아직 시작도 안 했으면 판정을 미룬다. 여기서 안 기다리면 요청 직후
            // 0.5초 만에 "안 걸렸습니다"가 나가서, 곧 시작될 컴파일을 무동작으로 잘못 보고한다
            // (2026-09-15 DefenceR 실측: recompile이 그렇게 두 번 무동작으로 보고됐다).
            if (WatchingCompile && !CompileSeen &&
                EditorApplication.timeSinceStartup < CompileDeadline) return;

            string commands = Pending;
            bool continued = !string.IsNullOrEmpty(commands);

            if (!continued)
            {
                string file;

                // 고른 사이에 파일이 사라지거나(남이 지움) 잠겨 있으면 이번엔 넘기고 다음 차례에 다시 고른다.
                try
                {
                    file = NextRequest();
                    if (file == null) return;

                    commands = File.ReadAllText(file);
                    File.Delete(file);
                }
                catch (IOException) { return; }
                catch (UnauthorizedAccessException) { return; }

                // 줄에 넣은 파일은 id 줄이 없어도 파일 이름으로 부른다 — 응답 파일 이름이 그것이다.
                string id = ExtractId(commands);
                if (id.Length == 0 && file != RequestFile)
                    id = Path.GetFileNameWithoutExtension(file).Replace("[", string.Empty).Replace("]", string.Empty);

                BatchId = id;
                BatchSession = ExtractLine(commands, "session ");
                BatchFrom = file == RequestFile ? "request.txt" : "requests/" + Path.GetFileName(file);
                PlayRequested = false;
                DropOldAnswers();

                ScenesAtStart = SceneLayout();
                ScenesMovedTo = string.Empty;
                ScenesMovedInPlay = false;
                KeepScenes = false;

                // 앞 배치가 예외로 끝났으면 남아 있을 수 있다 — 이 배치에 엉뚱한 명령이 끼어든다.
                _repeatLine = null;
                _refused = false;
                UntilResult = string.Empty;
                _crop = null;
                SessionState.EraseFloat(CompileCutKey);

                // 이제부터 이 배치가 끝날 때까지 콘솔을 받는다. 앞 배치가 남긴 것은 버린다.
                BatchActive = true;
                if (File.Exists(ConsoleFile)) File.Delete(ConsoleFile);

                // 새 배치가 왔다는 건 앞 배치가 끝났다는 뜻이다. 그때까지 남아 있는 감시는
                // 주인이 없으므로 **보고하지 않고 버린다** — 안 그러면 이 배치의 첫 이어달리기에
                // 엉뚱한 컴파일 판정이 붙는다.
                if (WatchingCompile) ClearWatch();
            }

            Pending = string.Empty;
            WaitUntil = 0;

            // 기다렸다 이어서 도는 경우엔 앞선 기록을 지우지 않는다 — 지우면 무엇을 했는지 사라진다.
            Run(commands, continued);
        }

        /// <summary>
        /// 브릿지가 켠 플레이에서 컴파일이 플레이 끝을 기다리고 있으면 플레이를 멈춰 컴파일이 돌게 한다.
        /// 사람이 켠 플레이는 건드리지 않는다.
        /// </summary>
        private static void StopIfCompileWaitsForPlay()
        {
            if (!EditorApplication.isPlaying || !EditorApplication.isPlayingOrWillChangePlaymode || !PlayOwned)
            {
                _compileInPlaySince = 0;
                return;
            }

            double now = EditorApplication.timeSinceStartup;

            if (_compileInPlaySince == 0)
            {
                _compileInPlaySince = now;
                return;
            }

            float cut = SessionState.GetFloat(CompileCutKey, 0);
            if (now - _compileInPlaySince < (cut > 0 ? cut : CompileInPlayGrace)) return;

            _compileInPlaySince = 0;
            PlayCut = true;
            WaitUntil = 0;

            Debug.Log("[에이전트 브릿지] 스크립트가 바뀌어 컴파일이 플레이 끝을 기다리고 있어, 브릿지가 켠 플레이를 멈춥니다.");
            EditorApplication.isPlaying = false;
        }

        /// <summary>
        /// 공백으로 낱말을 가른다. 큰따옴표로 감싼 것은 공백이 있어도 한 낱말이다(<c>"Main Menu/Start"</c>).
        /// </summary>
        internal static List<string> SplitWords(string text)
        {
            var words = new List<string>();
            var word = new StringBuilder();
            bool quoted = false;

            foreach (char ch in text ?? "")
            {
                if (ch == '"') { quoted = !quoted; continue; }

                if (char.IsWhiteSpace(ch) && !quoted)
                {
                    if (word.Length > 0) { words.Add(word.ToString()); word.Clear(); }
                    continue;
                }

                word.Append(ch);
            }

            if (word.Length > 0) words.Add(word.ToString());

            return words;
        }

        // ── wait-until ─────────────────────────────────────────────────────────

        /// <summary>기다리는 조건 — <c>log\t글자</c> 또는 <c>exists\t이름</c>. 빈 값이면 기다리지 않는다.</summary>
        private static string Until
        {
            get => SessionState.GetString(UntilKey, string.Empty);
            set => SessionState.SetString(UntilKey, value ?? string.Empty);
        }

        private static string UntilResult
        {
            get => SessionState.GetString(UntilResultKey, string.Empty);
            set => SessionState.SetString(UntilResultKey, value ?? string.Empty);
        }

        private static double UntilNumber(string key) =>
            double.TryParse(SessionState.GetString(key, "0"), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;

        private static void SetUntilNumber(string key, double value) =>
            SessionState.SetString(key, value.ToString(CultureInfo.InvariantCulture));

        /// <summary>wait-until log &lt;글자&gt; [최대초] | wait-until exists &lt;이름·경로&gt; [최대초]</summary>
        private static bool StartUntil(string argument, StringBuilder report)
        {
            var words = SplitWords(argument);
            string kind = words.Count > 0 ? words[0] : "";

            if ((kind != "log" && kind != "exists") || words.Count < 2)
            {
                report.AppendLine("!! 형식: wait-until log <글자> [최대초]  또는  wait-until exists <이름·경로> [최대초]  (공백이 있으면 큰따옴표로)");
                return false;
            }

            double seconds = UntilDefault;
            int end = words.Count;

            if (words.Count > 2 && double.TryParse(words[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            {
                if (double.IsNaN(parsed) || double.IsInfinity(parsed) || parsed <= 0)
                {
                    report.AppendLine($"!! 최대초가 이상합니다: {words[^1]}");
                    return false;
                }

                seconds = Math.Min(parsed, UntilMax);
                end--;
            }

            string what = string.Join(" ", words.Skip(1).Take(end - 1));
            double now = EditorApplication.timeSinceStartup;

            Until = kind + "\t" + what;
            SessionState.SetBool(UntilHitKey, kind == "log" && ConsoleSoFarHas(what));
            SessionState.SetBool(UntilInPlayKey, EditorApplication.isPlaying);
            SetUntilNumber(UntilStartKey, now);
            SetUntilNumber(UntilDeadlineKey, now + seconds);

            if (kind == "exists" && !EditorApplication.isPlaying)
                report.AppendLine("   (편집 모드입니다 — 열린 씬에서 찾습니다)");

            return true;
        }

        /// <summary>
        /// 이 구간에서 이미 나온 로그(앞 구간 응답 뒤로 쌓인 것)에 그 글자가 있는가. <c>play</c>·<c>call</c> 바로 뒤에
        /// 기다리면 기다리기 전에 지나간 로그를 놓쳐 끝까지 헛기다린다.
        /// </summary>
        private static bool ConsoleSoFarHas(string text)
        {
            try { return File.Exists(ConsoleFile) && File.ReadAllText(ConsoleFile, Encoding.UTF8).Contains(text); }
            catch (Exception) { return false; }
        }

        /// <summary>조건이 맞았거나 시간이 다 됐으면 결과를 남기고 true. 아니면 계속 기다린다.</summary>
        private static bool UntilDone()
        {
            string until = Until;
            int tab = until.IndexOf('\t');
            string kind = tab < 0 ? until : until.Substring(0, tab);
            string what = tab < 0 ? "" : until.Substring(tab + 1);

            double now = EditorApplication.timeSinceStartup;
            double took = now - UntilNumber(UntilStartKey);
            bool met;

            try
            {
                met = kind == "log"
                    ? SessionState.GetBool(UntilHitKey, false)
                    : BridgeTree.Find(what).Any(t => t != null && t.gameObject.activeInHierarchy);
            }
            catch (Exception e)
            {
                UntilResult = $"!! 조건을 확인하다 실패했습니다({e.GetType().Name}: {e.Message}) — 기다리지 않고 넘어갑니다.";
                Until = string.Empty;
                return true;
            }

            string label = kind == "log" ? $"로그 \"{what}\"" : $"오브젝트 {what}";

            if (met) UntilResult = $"   {label} — {took:0.0}초 만에 맞았습니다.";
            else if (SessionState.GetBool(UntilInPlayKey, false) && !EditorApplication.isPlaying)
                UntilResult = $"!! {label} — 기다리는 사이 플레이가 끝나 {took:0}초 만에 그만뒀습니다. 이어지는 명령은 그대로 돕니다.";
            else if (now >= UntilNumber(UntilDeadlineKey)) UntilResult = $"!! {label} — {took:0}초 기다렸지만 맞지 않았습니다. 이어지는 명령은 그대로 돕니다.";
            else return false;

            Until = string.Empty;
            return true;
        }

        // ── timescale ──────────────────────────────────────────────────────────

        private static void SetTimeScale(string argument, StringBuilder report)
        {
            if (!EditorApplication.isPlaying)
            {
                // 편집 모드에서 바꾸면 프로젝트 설정(TimeManager)에 그대로 남는다.
                report.AppendLine("!! timescale 은 플레이 중에만 씁니다. play 먼저 넣으세요.");
                return;
            }

            if (!PlayIsMine(out string why))
            {
                Refuse(report, why);
                return;
            }

            if (!float.TryParse(argument.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float scale) ||
                float.IsNaN(scale) || float.IsInfinity(scale) || scale < 0 || scale > TimeScaleMax)
            {
                report.AppendLine($"!! 형식: timescale <배율>  (0 ~ {TimeScaleMax}, 1 이 보통 속도)");
                return;
            }

            if (SessionState.GetString(TimeScaleBeforeKey, string.Empty).Length == 0)
                SessionState.SetString(TimeScaleBeforeKey, Time.timeScale.ToString(CultureInfo.InvariantCulture));

            report.AppendLine($"   {Time.timeScale:0.##} → {scale:0.##} (플레이가 끝나면 되돌립니다. Time.timeScale 을 따르지 않는 시뮬레이션은 안 바뀝니다)");
            Time.timeScale = scale;
        }

        private static void RestoreTimeScale()
        {
            string before = SessionState.GetString(TimeScaleBeforeKey, string.Empty);
            if (before.Length == 0) return;

            SessionState.EraseString(TimeScaleBeforeKey);

            if (float.TryParse(before, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) &&
                !Mathf.Approximately(Time.timeScale, value))
                Time.timeScale = value;
        }

        // ── shot 영역 ──────────────────────────────────────────────────────────

        /// <summary>
        /// 찍은 뒤 잘라 낼 그림과 영역(화면 픽셀, 왼쪽 아래 기준)·찍을 때의 화면 크기. 찍은 뒤 컴파일이 끼면 도메인
        /// 리로드를 넘겨야 해서 SessionState 에 둔다.
        /// </summary>
        private static (string file, Rect area, int width, int height)? _crop
        {
            get
            {
                string[] v = SessionState.GetString(CropKey, string.Empty).Split('\t');
                if (v.Length != 7) return null;

                float F(int i) => float.Parse(v[i], CultureInfo.InvariantCulture);

                try { return (v[0], new Rect(F(1), F(2), F(3), F(4)), (int)F(5), (int)F(6)); }
                catch (FormatException) { return null; }
            }
            set
            {
                if (value == null) { SessionState.EraseString(CropKey); return; }

                var (file, area, width, height) = value.Value;
                SessionState.SetString(CropKey, string.Join("\t", file,
                    area.x.ToString(CultureInfo.InvariantCulture), area.y.ToString(CultureInfo.InvariantCulture),
                    area.width.ToString(CultureInfo.InvariantCulture), area.height.ToString(CultureInfo.InvariantCulture),
                    width.ToString(CultureInfo.InvariantCulture), height.ToString(CultureInfo.InvariantCulture)));
            }
        }

        private static bool ScreenArea(string target, StringBuilder report, out Rect area)
        {
            area = default;

            var found = BridgeTree.Find(target).Where(t => t is RectTransform && t.gameObject.activeInHierarchy).ToList();

            if (found.Count == 0)
            {
                report.AppendLine($"!! 켜진 UI 를 찾지 못했습니다: {target} (shot 영역은 UI 만 됩니다)");
                return false;
            }

            if (found.Count > 1)
            {
                report.AppendLine($"!! {found.Count}개가 맞습니다 — 경로를 더 붙이세요: " +
                                  string.Join(" / ", found.Take(5).Select(BridgeTree.PathOf)));
                return false;
            }

            var rt = (RectTransform)found[0];

            // 같은 구간에서 막 연 창은 아직 배치 계산 전이다 — 그림은 프레임 끝(계산 뒤)에 찍히므로 영역도 계산 뒤에 잰다.
            Canvas.ForceUpdateCanvases();

            Canvas canvas = rt.GetComponentInParent<Canvas>();
            Camera cam = null;

            // 카메라를 비워 둔 카메라·월드 캔버스는 유니티가 주 카메라로 그린다(BridgeScreen 의 화면 계산과 같은 기준).
            if (canvas != null && canvas.rootCanvas.renderMode != RenderMode.ScreenSpaceOverlay)
                cam = canvas.rootCanvas.worldCamera != null ? canvas.rootCanvas.worldCamera : Camera.main;

            var corners = new Vector3[4];
            rt.GetWorldCorners(corners);

            var points = corners.Select(c => RectTransformUtility.WorldToScreenPoint(cam, c)).ToArray();
            float xMin = points.Min(p => p.x), xMax = points.Max(p => p.x);
            float yMin = points.Min(p => p.y), yMax = points.Max(p => p.y);

            xMin = Mathf.Max(0, xMin); yMin = Mathf.Max(0, yMin);
            xMax = Mathf.Min(Screen.width, xMax); yMax = Mathf.Min(Screen.height, yMax);

            if (float.IsNaN(xMin + xMax + yMin + yMax) || xMax - xMin < 1 || yMax - yMin < 1)
            {
                report.AppendLine($"!! {BridgeTree.PathOf(rt)} 이 화면 밖이거나 크기가 없습니다.");
                return false;
            }

            area = Rect.MinMaxRect(xMin, yMin, xMax, yMax);
            return true;
        }

        private static void Crop(StringBuilder report)
        {
            var (file, area, width, height) = _crop.Value;

            if (!File.Exists(file))
            {
                report.AppendLine($"!! {file} 이 아직 안 생겨 자르지 못했습니다 — 통째 그림도 없습니다.");
                return;
            }

            var source = new Texture2D(2, 2);

            try
            {
                if (!source.LoadImage(File.ReadAllBytes(file)))
                {
                    report.AppendLine($"!! {file} 을 읽지 못해 자르지 못했습니다.");
                    return;
                }

                // 그림 크기가 찍을 때 화면 크기와 다를 수 있다(고해상도 화면 등) — 비율로 맞춘다.
                float sx = (float)source.width / width, sy = (float)source.height / height;
                int x = Mathf.Clamp(Mathf.FloorToInt(area.xMin * sx), 0, source.width - 1);
                int y = Mathf.Clamp(Mathf.FloorToInt(area.yMin * sy), 0, source.height - 1);
                int w = Mathf.Clamp(Mathf.CeilToInt(area.xMax * sx), x + 1, source.width) - x;
                int h = Mathf.Clamp(Mathf.CeilToInt(area.yMax * sy), y + 1, source.height) - y;

                var cut = new Texture2D(w, h, TextureFormat.RGBA32, false);

                try
                {
                    cut.SetPixels(source.GetPixels(x, y, w, h));
                    cut.Apply();
                    File.WriteAllBytes(file, cut.EncodeToPNG());
                }
                finally { UnityEngine.Object.DestroyImmediate(cut); }

                report.AppendLine($"   {file} 를 {w}x{h} 로 잘랐습니다(화면 {source.width}x{source.height} 중 왼쪽 위 ({x}, {source.height - y - h})).");
            }
            finally { UnityEngine.Object.DestroyImmediate(source); }
        }

        /// <summary>컴파일 때문에 브릿지가 플레이를 멈췄다 — 다음 구간 머리에서 알리고 플레이 구간을 건너뛴다.</summary>
        private static bool PlayCut
        {
            get => SessionState.GetBool(PlayCutKey, false);
            set => SessionState.SetBool(PlayCutKey, value);
        }

        /// <summary>
        /// 끊긴 플레이 안에서 돌 예정이던 명령(첫 <c>stop</c> 까지)을 뺀다. stop 이 없으면 남은 것이 모두 플레이
        /// 안의 명령이었다.
        /// </summary>
        private static string SkipCutPlay(string commands, StringBuilder report)
        {
            var lines = commands.Split('\n').Select(l => l.Trim()).ToArray();
            int stop = Array.FindIndex(lines, l => l == "stop" || l.StartsWith("stop "));
            int end = stop < 0 ? lines.Length : stop + 1;

            var skipped = lines.Take(end)
                .Where(l => l.Length > 0 && !l.StartsWith("#") && !l.StartsWith("id ") && !l.StartsWith("session ")).ToArray();

            if (skipped.Length > 0) report.AppendLine("!! 컴파일로 플레이가 끊겨 건너뜀: " + string.Join(" / ", skipped));

            return string.Join("\n", lines.Skip(end));
        }

        private static void Run(string commands, bool append)
        {
            var report = new StringBuilder();

            report.AppendLine((append ? "# 이어서" : "# 실행") + Label() + " " + Stamp());

            if (UntilResult.Length > 0)
            {
                report.AppendLine(UntilResult);
                UntilResult = string.Empty;
            }

            if (_crop != null)
            {
                try { Crop(report); }
                catch (Exception e) { report.AppendLine("!! 그림을 자르지 못했습니다: " + e.Message); }
                finally { _crop = null; }
            }

            if (PlayCut)
            {
                PlayCut = false;
                report.AppendLine("!! 스크립트가 바뀌어 컴파일이 플레이 끝을 기다리고 있어, 브릿지가 켠 플레이를 멈췄습니다.");

                // 새 배치면 끊긴 플레이와 상관없는 명령이다 — 알리기만 한다.
                if (append) commands = SkipCutPlay(commands, report);
            }

            if (append) ReportCompile(report);
            else
            {
                int waiting = QueueCount();
                report.AppendLine($"   받은 곳: {BatchFrom}" + (waiting > 0 ? $" · 뒤에 기다리는 배치 {waiting}개"
                    : waiting < 0 ? " · 기다리는 배치 수는 못 셌습니다" : ""));
                WarnIfStale(report);
            }

            // 앞 구간이 play 로 끝났으면 실제로 들어갔었는지 본다. 못 들어가도(컴파일 오류 등) 유니티가
            // 상태 변화 이벤트를 먼저 쏘기도 해서, 주인 표시가 지워진 것만으로는 못 가린다(SDK Host 실측).
            if (append && PlayRequested)
            {
                PlayRequested = false;

                if (!PlayEntered)
                    report.AppendLine("!! play 가 플레이에 들어가지 못했습니다(컴파일 오류 등 — 위·아래 콘솔 참고). " +
                                      "이어지는 명령은 편집 모드에서 돕니다.");
            }


            try
            {
                var lines = commands.Split('\n');

                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();

                    if (line.Length == 0 || line.StartsWith("#")) continue;

                    report.AppendLine($"> {line}");

                    string before = SceneLayout();
                    bool waits;

                    // 명령이 던져도 그 전에 씬을 옮겼을 수 있다.
                    try { waits = Execute(line, report); }
                    finally { NoteSceneMove(before, line); }

                    if (_refused)
                    {
                        _refused = false;

                        // 이어달리기 중이면 앞 구간은 이미 돌았다 — "다시 보내라"를 통째로 따르면 그게 두 번 돈다.
                        var skipped = lines.Skip(i + 1).Select(l => l.Trim())
                            .Where(l => l.Length > 0 && !l.StartsWith("#") && !l.StartsWith("id ") && !l.StartsWith("session ")).ToArray();

                        if (skipped.Length > 0) report.AppendLine("!! 건너뜀: " + string.Join(" / ", skipped));
                        break;
                    }

                    if (!waits) continue;

                    // refresh·play는 도메인 리로드를, wait·shot은 시간을 기다린다. 남은 명령은 이어서 돌린다.
                    // 남은 게 없어도 빈 줄 하나를 남긴다 — 그래야 기다림이 끝난 뒤 '완료'가 찍힌다.
                    string rest = string.Join("\n", lines, i + 1, lines.Length - i - 1).Trim();

                    // 조건이 안 돼서 못 돈 명령은 남은 것 앞에 도로 붙인다. 여기서 안 붙이면
                    // 아래 대입이 그 줄을 덮어써 통째로 사라진다.
                    if (_repeatLine != null)
                    {
                        rest = (_repeatLine + "\n" + rest).Trim();
                        _repeatLine = null;
                    }

                    Pending = rest.Length > 0 ? rest : "#";

                    Flush(report, "대기 중 — 끝나면 남은 명령을 이어서 실행합니다.", append);
                    return;
                }
            }
            catch (Exception e)
            {
                report.AppendLine("!! " + e);
            }

            // 씬 되돌리기는 덧붙인 안전장치다 — 여기서 난 예외로 배치의 끝 표시가 빠지면 안 된다.
            try { RestoreScenes(report); }
            catch (Exception e) { report.AppendLine("!! 열린 씬을 확인하다 실패했습니다: " + e.Message); }

            Flush(report, "완료", append);
        }

        /// <summary>
        /// 명령 하나가 씬 배치를 바꿨는지 적는다. 바뀐 뒤의 배치를 남겨 두는 건, 끝날 때 그와 다르면 그 뒤에
        /// (wait 사이에) 사람이 바꾼 것이라 되돌리면 안 되기 때문이다.
        /// </summary>
        private static void NoteSceneMove(string before, string line)
        {
            try
            {
                string after = SceneLayout();

                if (before.Length > 0 && after.Length > 0)
                {
                    if (before != after) ScenesMovedTo = after;
                    return;
                }

                // play·stop 은 원래 씬을 바꾸고(유니티가 끝나면 되돌린다) 그 사이는 비교할 수 없다. 그 밖의 명령이
                // 플레이를 끼고 돌았으면 씬을 바꿨는지 모른다는 것만 남긴다.
                string command = line.Split(' ')[0];

                if (command != "play" && command != "stop" && command != "wait" && command != "shot" && before != after)
                    ScenesMovedInPlay = true;
            }
            catch (Exception)
            {
                ScenesMovedInPlay = true;
            }
        }

        /// <summary>
        /// 열린 씬 배치를 한 문자열로. 씬마다 <c>경로 탭 내림/올림 탭 활성</c> 한 줄, 마지막 줄은 프리팹 편집 화면.
        /// 플레이 중에는 씬 목록이 게임 것이라 빈 값을 돌려준다.
        /// </summary>
        private static string SceneLayout()
        {
            // stop 직후에는 isPlayingOrWillChangePlaymode 가 먼저 false 가 되고 isPlaying 은 아직 true 다 — 그때 아래가
            // 던져서 배치의 남은 명령이 버려졌다(2026-11-09 DefenceR). 둘 다 본다.
            if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode) return string.Empty;

            var text = new StringBuilder();

            foreach (SceneSetup setup in EditorSceneManager.GetSceneManagerSetup())
                text.Append(setup.path).Append('\t').Append(setup.isLoaded ? '1' : '0')
                    .Append('\t').Append(setup.isActive ? '1' : '0').Append('\n');

            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();

            return text.Append("prefab\t").Append(stage == null ? string.Empty : stage.assetPath).ToString();
        }

        /// <summary>
        /// 배치가 열린 씬을 바꾼 채 끝나면 받았을 때의 배치로 되돌린다. 작업할 씬으로 옮겨 놓고 끝나면 그 씬이 열린
        /// 채로 남아, 나중에 그 파일을 밖에서 고칠 때 유니티가 다시 불러올지 묻는 창을 띄우고 사람이 누를 때까지
        /// 브릿지가 멈춘다(2026-11-09 DefenceR). 저장 안 한 변경이 있으면 되돌리면 그게 사라지므로 알리기만 한다.
        /// </summary>
        private static void RestoreScenes(StringBuilder report)
        {
            string start = ScenesAtStart;
            string movedTo = ScenesMovedTo;
            bool movedInPlay = ScenesMovedInPlay;
            bool keep = KeepScenes;

            ScenesAtStart = string.Empty;
            ScenesMovedTo = string.Empty;
            ScenesMovedInPlay = false;
            KeepScenes = false;

            if (keep && (movedTo.Length > 0 || movedInPlay))
            {
                report.AppendLine("   keep-scenes — 이 배치가 바꾼 씬 배치를 그대로 둡니다.");
                return;
            }

            if (movedInPlay)
                report.AppendLine("!! 플레이를 낀 명령이 씬을 바꿨는지 알 수 없어 열린 씬을 되돌리지 않았습니다. " +
                                  "다른 씬으로 플레이하려면 play <씬 경로> 를 씁니다.");

            if (movedTo.Length == 0) return;

            string now = SceneLayout();

            if (start.Length == 0 || now.Length == 0)
            {
                report.AppendLine("!! 이 배치가 열린 씬을 바꿨는데 " + (start.Length == 0 ? "받았을 때" : "끝날 때") +
                                  " 플레이 중이라 되돌리지 못했습니다. 지금 " +
                                  (now.Length == 0 ? "(플레이 중)" : DescribeLayout(now)));
                return;
            }

            if (now == start) return;

            string change = $"받았을 때 {DescribeLayout(start)} → 지금 {DescribeLayout(now)}";

            // 배치가 마지막으로 바꾼 뒤에 또 바뀌었으면 사람이 wait 사이에 옮긴 것이다. 그걸 되돌리면 사람 화면을 뺏는다.
            if (now != movedTo)
            {
                report.AppendLine($"!! 이 배치가 열린 씬을 바꿨고 그 뒤에 다른 손이 또 바꿔서 되돌리지 않았습니다. {change}");
                return;
            }

            string[] lines = start.Split('\n');
            string startStage = lines[lines.Length - 1].Substring("prefab\t".Length);
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            string nowStage = stage == null ? string.Empty : stage.assetPath;

            var blockers = new List<string>();

            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);

                if (scene.isDirty) blockers.Add("저장 안 한 씬 " + (scene.path.Length == 0 ? "(untitled)" : scene.path));
            }

            if (stage != null && stage.scene.isDirty) blockers.Add("저장 안 한 프리팹 " + nowStage);
            if (lines.Take(lines.Length - 1).Any(l => l.StartsWith("\t"))) blockers.Add("받았을 때 저장한 적 없는 새 씬이 있었음");
            if (startStage.Length > 0 && startStage != nowStage) blockers.Add("받았을 때 다른 프리팹을 편집 중이었음");

            if (blockers.Count > 0)
            {
                report.AppendLine($"!! 이 배치가 열린 씬을 바꿨는데 되돌리지 못했습니다({string.Join(", ", blockers)}). {change}");
                report.AppendLine("   작업할 씬은 SceneEdit.Run 으로 곁에 열어 고치면 배치가 그대로 남습니다.");
                return;
            }

            try
            {
                if (startStage.Length == 0 && stage != null) StageUtility.GoToMainStage();

                RestoreLayout(lines.Take(lines.Length - 1).Select(l =>
                {
                    string[] parts = l.Split('\t');
                    return new SceneSetup { path = parts[0], isLoaded = parts[1] == "1", isActive = parts[2] == "1" };
                }).ToArray());

                report.AppendLine($"!! 이 배치가 열린 씬을 바꿔서 받았을 때대로 되돌렸습니다. {change}");
                report.AppendLine("   작업할 씬은 SceneEdit.Run 으로 곁에 열어 고칩니다. 사람에게 보여 주려고 연 것이면 배치에 keep-scenes 를 넣습니다.");
            }
            catch (Exception e)
            {
                report.AppendLine($"!! 이 배치가 열린 씬을 바꿨고 되돌리다 실패했습니다: {e.Message}. {change}");
            }
        }

        /// <summary>
        /// 달라진 씬만 열고 닫아 맞춘다. RestoreSceneManagerSetup 은 그대로인 씬까지 다시 불러올 수 있어 쓰지 않는다 —
        /// 그러면 사람이 손대지 않은 씬의 선택·되돌리기 기록이 날아간다.
        /// </summary>
        private static void RestoreLayout(SceneSetup[] wanted)
        {
            // 먼저 열어야 닫을 때 열린 씬이 하나도 없는 순간이 안 생긴다.
            foreach (SceneSetup setup in wanted)
            {
                Scene scene = SceneManager.GetSceneByPath(setup.path);

                if (!scene.IsValid())
                    EditorSceneManager.OpenScene(setup.path,
                        setup.isLoaded ? OpenSceneMode.Additive : OpenSceneMode.AdditiveWithoutLoading);
                else if (setup.isLoaded && !scene.isLoaded)
                    EditorSceneManager.OpenScene(setup.path, OpenSceneMode.Additive);
            }

            SceneSetup active = wanted.FirstOrDefault(s => s.isActive);

            if (active != null) SceneManager.SetActiveScene(SceneManager.GetSceneByPath(active.path));

            var keep = new HashSet<string>(wanted.Select(s => s.path));

            for (int i = SceneManager.sceneCount - 1; i >= 0; i--)
            {
                Scene scene = SceneManager.GetSceneAt(i);

                if (!keep.Contains(scene.path)) EditorSceneManager.CloseScene(scene, true);
            }

            foreach (SceneSetup setup in wanted)
            {
                Scene scene = SceneManager.GetSceneByPath(setup.path);

                if (!setup.isLoaded && scene.isLoaded) EditorSceneManager.CloseScene(scene, false);
            }

            for (int i = 1; i < wanted.Length; i++)
                EditorSceneManager.MoveSceneAfter(SceneManager.GetSceneByPath(wanted[i].path),
                    SceneManager.GetSceneByPath(wanted[i - 1].path));
        }

        private static string DescribeLayout(string layout)
        {
            var parts = new List<string>();

            foreach (string line in layout.Split('\n'))
            {
                string[] cells = line.Split('\t');

                if (cells[0] == "prefab")
                {
                    if (cells[1].Length > 0) parts.Add("프리팹 " + cells[1]);
                    continue;
                }

                string name = cells[0].Length == 0 ? "(untitled)" : cells[0];
                parts.Add(name + (cells[1] == "0" ? "(내림)" : string.Empty));
            }

            return "[" + string.Join(" · ", parts) + "]";
        }

        /// <summary>명령 하나를 실행한다. 컴파일을 기다려야 하면 true.</summary>
        private static bool Execute(string line, StringBuilder report)
        {
            int space = line.IndexOf(' ');
            string command = space < 0 ? line : line.Substring(0, space);
            string argument = space < 0 ? string.Empty : line.Substring(space + 1).Trim();

            switch (command)
            {
                case "refresh":
                    if (EditorApplication.isPlaying) return StopOwnPlay(line, report);

                    WatchCompile(RefreshGrace);
                    AssetDatabase.Refresh();
                    return true;

                case "recompile":
                    // refresh는 유니티가 "바뀐 파일"을 스스로 찾아야 도는데, 밖에서 고친 .cs를 놓칠 때가 있다.
                    // 이건 refresh가 "컴파일 안 걸렸다"고 보고했는데 고친 게 분명할 때 쓰는 탈출구다.
                    //
                    // CleanBuildCache를 쓰는 이유는 "캐시된 빌드 결과를 모두 지워 전체 스크립트를 다시
                    // 빌드"가 문서상 보장이기 때문이다. 기본값(None)은 "바뀐 스크립트만"이라, 변경 감지가
                    // 실패한 상황 — 정확히 이 명령을 쓰는 상황 — 에서 무엇을 하는지 보장이 없다.
                    // 탈출구는 느려도 확실한 쪽이 맞다. 대신 전부 다시 만들어 수 분 걸린다.
                    //
                    // 주의: 컴파일이 돌았는지를 Library/ScriptAssemblies의 DLL 시각으로 재지 말 것.
                    // 유니티(Bee)는 Library/Bee/artifacts에 만들고 내용이 달라졌을 때만 저기로 복사하므로,
                    // 소스가 그대로면 다시 컴파일해도 시각이 안 변한다 — 2026-09-15에 그걸 근거로
                    // "이 명령이 무동작"이라는 틀린 결론을 냈다(실제로는 두 번 다 돌고 있었다).
                    if (EditorApplication.isPlaying) return StopOwnPlay(line, report);

                    report.AppendLine("   전체를 다시 만듭니다 — 프로젝트에 따라 수 분 걸립니다.");

                    WatchCompile(RecompileGrace);
                    AssetDatabase.Refresh();
                    CompilationPipeline.RequestScriptCompilation(RequestScriptCompilationOptions.CleanBuildCache);
                    return true;

                case "id":
                    // 배치를 읽기 전에 이미 뽑아 뒀다. 여기서는 넘긴다.
                    return false;

                case "keep-scenes":
                    KeepScenes = true;
                    return false;

                case "session":
                    // 배치를 읽을 때 이미 뽑아 뒀다.
                    return false;

                case "menu":
                    if (!EditorApplication.ExecuteMenuItem(argument))
                        report.AppendLine($"!! 메뉴를 찾지 못했습니다: {argument}");
                    return false;

                case "call":
                    CallMethod(argument, report);
                    return false;

                case "play":
                    if (EditorApplication.isPlaying)
                    {
                        // 남이 하던 플레이에 올라타면 이 배치의 명령이 그 안에서 돌고, 끝의 stop 이 그걸 끊는다.
                        if (!PlayIsMine(out string why)) Refuse(report, "이미 " + why);

                        return false;
                    }

                    // 씬을 대면 열린 씬은 그대로 두고 그 씬으로 시작한다. 플레이가 끝나면 원래 시작 씬으로 돌린다.
                    if (argument.Length > 0)
                    {
                        var start = AssetDatabase.LoadAssetAtPath<SceneAsset>(argument);

                        if (start == null)
                        {
                            Refuse(report, "씬을 찾지 못했습니다: " + argument, false);
                            return false;
                        }

                        if (!PlayStartSet)
                        {
                            SceneAsset previous = EditorSceneManager.playModeStartScene;
                            PlayStartBefore = previous == null ? string.Empty : AssetDatabase.GetAssetPath(previous);
                            PlayStartSet = true;
                        }

                        EditorSceneManager.playModeStartScene = start;
                    }

                    PlayOwned = true;
                    PlaySession = BatchSession;
                    PlayEntered = false;
                    PlayRequested = true;
                    EditorApplication.isPlaying = true;
                    return true;

                case "stop":
                    if (!EditorApplication.isPlaying) return false;

                    // 사람 플레이는 적힌 대로 끈다(묻고 넣는 것은 넣는 쪽 몫). 다른 세션 플레이는 그 세션이 끈다.
                    if (PlayOwned && PlaySession != BatchSession)
                    {
                        PlayIsMine(out string why);
                        Refuse(report, why);
                        return false;
                    }

                    EditorApplication.isPlaying = false;
                    return true;

                case "wait":
                    WaitUntil = EditorApplication.timeSinceStartup + ParseSeconds(argument);
                    return true;

                case "wait-until":
                    return StartUntil(argument, report);

                case "timescale":
                    SetTimeScale(argument, report);
                    return false;

                case "compile-cut":
                    // 「컴파일이 플레이 끝을 기다리면 끊기」를 시험할 때 기본 10초를 줄인다. 이 배치에만 걸린다.
                    if (!float.TryParse(argument.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float cutAfter) ||
                        float.IsNaN(cutAfter) || float.IsInfinity(cutAfter) || cutAfter < 0.5f || cutAfter > CompileInPlayGrace)
                    {
                        report.AppendLine($"!! 형식: compile-cut <초>  (0.5 ~ {CompileInPlayGrace})");
                        return false;
                    }

                    SessionState.SetFloat(CompileCutKey, cutAfter);
                    report.AppendLine($"   이 배치에서는 컴파일이 플레이 끝을 {cutAfter:0.#}초 기다리면 끊습니다.");
                    return false;

                case "shot":
                    return Shot(argument, report);

                case "capture":
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(argument);

                    if (prefab == null) report.AppendLine($"!! 프리팹을 찾지 못했습니다: {argument}");
                    else report.AppendLine("   " + PrefabPreviewCapture.Capture(prefab));

                    return false;

                default:
                    if (Extra.TryGetValue(command, out var handler)) return handler(argument, report);

                    report.AppendLine(OptionalCommands.TryGetValue(command, out string needs)
                        ? $"!! {command} 는 {needs} 가 있는 프로젝트에서만 됩니다."
                        : $"!! 모르는 명령: {command}");
                    return false;
            }
        }

        /// <summary>
        /// 컴파일은 플레이 중에 미뤄지므로 플레이를 먼저 끄고 같은 줄을 다시 돈다 — 단 <b>브릿지가 켠
        /// 플레이일 때만.</b> 사람이 하던 플레이면 끊지 않고 배치를 거둔다(<see cref="PlayOwned"/>).
        /// </summary>
        private static bool StopOwnPlay(string line, StringBuilder report)
        {
            if (!PlayIsMine(out string why))
            {
                Refuse(report, why);
                return false;
            }

            report.AppendLine("   브릿지가 켠 플레이라 먼저 정지합니다.");

            EditorApplication.isPlaying = false;

            _repeatLine = line;

            return true;
        }

        /// <summary>
        /// 배치를 여기서 멈추고 남은 명령을 버린다. 끝은 여느 배치처럼 <c># 완료</c>로 닫는다 — 기다리는
        /// 쪽은 그걸 보고 멈추고, 실행 여부는 <c>!! 실행 안 함</c> 줄로 가린다.
        /// </summary>
        private static void Refuse(StringBuilder report, string reason, bool aboutPlay = true)
        {
            // 읽는 쪽은 에이전트다 — "멈춰도 되면"으로 쓰면 스스로 괜찮다고 정하고 stop 을 붙여 다시 보낸다.
            string advice = !aboutPlay ? ""
                : PlayOwned ? " 그 세션이 stop 할 때까지 기다렸다 다시 보내세요(끊지 않았습니다)."
                : " 사람이 하던 플레이일 수 있어 멈추지 않았습니다. 사용자에게 물어 허락받은 뒤에만 배치 맨 앞에 stop 을 넣어 다시 보내세요.";

            report.AppendLine($"!! 실행 안 함 — {reason}.{advice}");

            _refused = true;
        }

        /// <summary>
        /// 지금 게임 화면을 파일로 남긴다. 플레이 모드에서만 뜻이 있다.
        /// 실제 기록은 프레임 끝에 일어나므로 잠깐 기다렸다 다음 명령으로 넘어간다.
        /// </summary>
        private static bool Shot(string name, StringBuilder report)
        {
            if (!EditorApplication.isPlaying)
            {
                report.AppendLine("!! 플레이 모드가 아닙니다. play 먼저 넣으세요.");
                return false;
            }

            Directory.CreateDirectory(ShotRoot);

            // shot <이름> <UI 이름·경로> — 그 UI 영역만 남긴다. 영역은 지금(찍는 순간) 잰다.
            var words = SplitWords(name ?? "");
            Rect? area = null;

            if (words.Count > 1)
            {
                string target = string.Join(" ", words.Skip(1));

                if (!ScreenArea(target, report, out Rect rect)) return false;

                area = rect;
            }

            // 이름에 경로(../)가 섞여도 PlayCapture 밖의 그림을 지우지 않게 이름만 쓴다.
            string safe = Path.GetFileName(words.Count > 0 ? words[0] : "");
            string file = $"{ShotRoot}/{(string.IsNullOrEmpty(safe) ? "shot" : safe)}.png";

            if (File.Exists(file)) File.Delete(file);

            ScreenCapture.CaptureScreenshot(file);
            report.AppendLine("   " + file);

            if (area != null) _crop = (file, area.Value, Screen.width, Screen.height);

            WaitUntil = EditorApplication.timeSinceStartup + 1.5;

            return true;
        }

        private static double ParseSeconds(string argument)
        {
            return double.TryParse(argument, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                ? Math.Clamp(value, 0, 120)
                : 1;
        }

        /// <summary>메뉴에 없는 생성기·검사를 이름으로 부른다. 메뉴를 늘리지 않고도 전부 닿을 수 있다.</summary>
        private static void CallMethod(string command, StringBuilder report)
        {
            // "타입.메서드 인자" — 인자는 하나까지, 문자열로만 넘긴다.
            int space = command.IndexOf(' ');

            string target = space < 0 ? command : command.Substring(0, space);
            string argument = space < 0 ? null : command.Substring(space + 1).Trim();

            int dot = target.LastIndexOf('.');

            if (dot < 0)
            {
                report.AppendLine($"!! 형식이 틀렸습니다(네임스페이스.타입.메서드): {target}");
                return;
            }

            string typeName = target.Substring(0, dot);
            string methodName = target.Substring(dot + 1);

            var type = FindType(typeName);

            if (type == null)
            {
                report.AppendLine($"!! 타입을 찾지 못했습니다: {typeName}");
                return;
            }

            // GetMethod(이름, 플래그)는 오버로드가 있으면 예외를 던진다(UnityEditor 쪽에 흔하다).
            // 이름으로 다 모은 뒤 부를 수 있는 모양만 고른다.
            MethodInfo noArgument = null;
            MethodInfo stringArgument = null;
            bool anyByName = false;

            foreach (var candidate in type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (candidate.Name != methodName) continue;

                anyByName = true;

                var signature = candidate.GetParameters();

                if (signature.Length == 0) noArgument ??= candidate;
                else if (signature.Length == 1 && signature[0].ParameterType == typeof(string))
                    stringArgument ??= candidate;
            }

            if (!anyByName)
            {
                report.AppendLine($"!! 찾지 못했습니다: {target}");
                return;
            }

            var method = argument != null ? stringArgument ?? noArgument : noArgument;

            if (method == null)
            {
                report.AppendLine(argument != null
                    ? $"!! 인자를 받는 판이 없습니다: {target}"
                    : $"!! 인자가 필요합니다: {target} <문자열>");
                return;
            }

            method.Invoke(null, method.GetParameters().Length == 1 ? new object[] { argument } : null);
        }

        /// <summary>
        /// 어셈블리 이름을 몰라도 타입을 찾는다. asmdef를 쓰는 프로젝트는 Assembly-CSharp이 아니라
        /// 제 이름의 어셈블리로 들어가므로, 흔한 두 곳을 먼저 보고 없으면 전부 훑는다.
        /// </summary>
        private static Type FindType(string typeName)
        {
            var type = Type.GetType($"{typeName}, Assembly-CSharp-Editor")
                       ?? Type.GetType($"{typeName}, Assembly-CSharp");

            if (type != null) return type;

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                type = assembly.GetType(typeName, false);

                if (type != null) return type;
            }

            return null;
        }

        /// <summary>
        /// 콘솔 한 줄을 받는다. <b>배치가 도는 동안이면 파일에 적는다</b> — 메모리에 두면
        /// 도메인 리로드(refresh·play)에 날아가서 정작 플레이 중의 로그를 못 받는다.
        /// </summary>
        private static void Collect(string condition, string stackTrace, LogType type)
        {
            if (!Enabled || !BatchActive) return;

            // 콘솔 파일 한도와 상관없이 본다 — 한도에 걸려 기다리던 줄을 놓치면 안 된다.
            try
            {
                string until = Until;

                if (until.StartsWith("log\t") && condition != null && condition.Contains(until.Substring(4)))
                    SessionState.SetBool(UntilHitKey, true);
            }
            catch (Exception) { }

            try
            {
                // 너무 쌓이면 멈춘다. 끊겼다는 것은 Flush가 파일 크기를 보고 응답에 적는다.
                var file = new FileInfo(ConsoleFile);

                if (file.Exists && file.Length >= ConsoleLimit) return;

                // 스택은 길기만 하고 대부분 쓸모없다. 오류일 때만 종류를 앞에 붙인다.
                string head = type == LogType.Log ? "" : $"[{type}] ";

                Directory.CreateDirectory(Root);
                File.AppendAllText(ConsoleFile, head + condition + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception)
            {
                // 로그를 적다 실패했다고 브릿지가 멈추면 안 된다. 그 줄만 버린다.
                // IOException 만 잡으면 권한 오류(UnauthorizedAccessException) 같은 것이 그대로 새어
                // 나간다 — 이 처리기는 유니티 로그 콜백이라 거기서 터지면 다른 로그 처리까지 흔든다.
            }
        }

        /// <summary>
        /// 이 패키지의 소스가 <b>지금 도는 코드보다 새로우면</b> 배치 첫머리에 알린다.
        ///
        /// 패키지를 고치고 <c>recompile</c> 없이 명령을 보내면 옛 코드가 실행되는데, 겉으로는
        /// 멀쩡히 도는 것처럼 보인다 — 2026-09-18에 브릿지 자신을 고쳐 놓고 그대로 시험해서
        /// "안 고쳐졌다"로 결론 낼 뻔했다. <b>양쪽 세션이 같은 자리에서 동시에 빠뜨렸다</b>.
        /// 기억해야만 발동하는 규칙은 그렇게 되므로 여기서 말해 준다.
        ///
        /// 프로젝트(<c>Assets/</c>) 쪽은 안 본다 — 파일이 많아 비싸고, 그쪽은 <c>refresh</c>가
        /// 컴파일 여부를 따로 보고한다.
        /// </summary>
        private static void WarnIfStale(StringBuilder report)
        {
            try
            {
                var info = PackageInfo.FindForAssembly(typeof(AgentBridge).Assembly);

                // 패키지가 아니라 프로젝트 안에 그대로 들어 있으면 이 경고는 뜻이 없다.
                if (info == null) return;

                var stale = Directory.GetFiles(info.resolvedPath, "*.cs", SearchOption.AllDirectories)
                    .Where(f => File.GetLastWriteTime(f) > LoadedAt)
                    .Select(Path.GetFileName)
                    .ToList();

                if (stale.Count == 0) return;

                report.AppendLine($"!! 패키지 소스 {stale.Count}개가 지금 도는 코드보다 새롭습니다 " +
                                  $"({string.Join(", ", stale.Take(3))}{(stale.Count > 3 ? " 외" : "")}). " +
                                  "recompile을 먼저 넣지 않으면 옛 코드가 실행됩니다.");
            }
            catch (Exception e)
            {
                // 못 읽었다고 배치를 막을 일은 아니다. 다만 **이 함수는 try 밖에서 불린다** — 여기서
                // 예외가 새면 요청 파일만 지워진 채 응답 없이 배치가 사라진다(2026-10-07 코드 검토).
                // 그래서 무엇이든 잡고, 못 봤다는 것은 남긴다.
                report.AppendLine($"   (옛 코드인지 확인하지 못했습니다: {e.GetType().Name})");
            }
        }

        /// <summary>이제부터 컴파일이 도는지 지켜본다. 컴파일을 거는 명령이 부른다.</summary>
        /// <param name="grace">유니티가 컴파일을 시작할 때까지 봐 줄 시간(초).</param>
        private static void WatchCompile(double grace)
        {
            WatchingCompile = true;
            CompiledCount = 0;
            CompileSeen = false;
            CompileDeadline = EditorApplication.timeSinceStartup + grace;
        }

        /// <summary>
        /// 지켜보기를 없던 일로 한다. <b>보고하지 않고 버릴 때</b> 쓴다 — 감시를 켠 배치가 끝나
        /// 버렸는데 상태만 남으면, 한참 뒤 엉뚱한 배치에 컴파일 판정이 붙는다(2026-09-18 코드 검토).
        /// </summary>
        private static void ClearWatch()
        {
            WatchingCompile = false;
            CompiledCount = 0;
            CompileSeen = false;
            CompileDeadline = 0;
        }

        /// <summary>
        /// 컴파일이 실제로 걸렸는지 보고한다.
        ///
        /// 이게 없으면 <c>refresh</c> 다음의 <c>call</c> 실패가 <b>오타인지 옛 어셈블리인지</b> 구분되지 않는다.
        /// 둘 다 "찾지 못했습니다"로 똑같이 나오기 때문이다 — 실제로 그것 때문에 하루에 세 번 헛돌았다
        /// (2026-09-15, DefenceR). 유니티가 밖에서 고친 .cs를 못 알아채는 일이 있어서 생기는 문제다.
        /// </summary>
        private static void ReportCompile(StringBuilder report)
        {
            if (!WatchingCompile) return;

            int count = CompiledCount;
            bool ran = CompileSeen;

            ClearWatch();

            if (ran)
            {
                // 개수는 알 수 있을 때만 붙인다 — 캐시로 채워지면 어셈블리별 이벤트가 안 떠서 0이다.
                report.AppendLine(count > 0
                    ? $"   컴파일 걸렸습니다 — 어셈블리 {count}개를 다시 만들었습니다."
                    : "   컴파일 걸렸습니다.");
                return;
            }

            report.AppendLine("   컴파일이 안 걸렸습니다 — 바뀐 스크립트를 찾지 못했습니다. " +
                              "방금 고친 코드인데 call이 \"찾지 못했습니다\"로 나오면 오타가 아니라 " +
                              "옛 어셈블리를 보고 있는 것이니 recompile을 넣으세요(전체를 다시 만들어 느립니다).");
        }

        private static void OnCompilationStarted(object context)
        {
            if (Enabled && WatchingCompile) CompileSeen = true;
        }

        private static void OnAssemblyCompiled(string assembly, CompilerMessage[] messages)
        {
            if (!Enabled) return;

            if (WatchingCompile)
            {
                CompiledCount++;
                CompileSeen = true;
            }

            var errors = new List<string>();

            foreach (var message in messages)
            {
                if (message.type != CompilerMessageType.Error) continue;

                errors.Add($"{message.file}({message.line}): {message.message}");
            }

            if (errors.Count == 0) return;

            var block = new StringBuilder();

            block.AppendLine();
            block.AppendLine($"# 컴파일 오류 {Stamp()}");

            foreach (string error in errors) block.AppendLine("  " + error);

            // 오류 블록이 '# 완료' 뒤에 붙으면 읽는 쪽은 배치가 안 끝난 것으로 본다. 오류를 고쳐도
            // 응답 파일은 그대로라 스스로 안 풀린다 — 2026-09-17에 그래서 브릿지가 한 번 잠겼고
            // 사용자가 로그를 지워야 했다. 이어서 돌 명령이 없으면 여기서 다시 닫는다.
            string id = BatchId;
            if (string.IsNullOrEmpty(Pending))
            {
                block.Append(Tail("완료"));
                BatchId = string.Empty;
                BatchActive = false;
            }

            WriteResponse(block.ToString(), true, id);
        }

        /// <summary>
        /// 응답을 쓴다. 배치 이름이 있으면 <c>responses/&lt;이름&gt;.txt</c> 에도 같은 것을 쓴다 — 다른 세션의 배치가
        /// 뒤이어 돌아 response.txt 를 덮어도 제 것은 남는다.
        /// </summary>
        private static void WriteResponse(string text, bool append, string id)
        {
            // 둘 중 하나가 막혀도(백신이 잠깐 잡는 등) 다른 쪽은 쓴다 — 줄 선 세션은 제 이름 쪽만 본다.
            string failed = null;

            if (!string.IsNullOrEmpty(id))
                failed = Write($"{AnswerDir}/{SafeName(id)}.txt", text, append);

            string main = Write(ResponseFile, text, append);
            if (main != null) Debug.LogWarning("[에이전트 브릿지] " + main);
            if (failed != null) Write(ResponseFile, "!! " + failed + Environment.NewLine, true);
        }

        private static string Write(string path, string text, bool append)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (append) File.AppendAllText(path, text, Encoding.UTF8);
                else File.WriteAllText(path, text, Encoding.UTF8);
                return null;
            }
            catch (Exception e)
            {
                return $"{path} 에 쓰지 못했습니다({e.GetType().Name}).";
            }
        }

        private static string SafeName(string id)
        {
            var name = new StringBuilder();
            foreach (char c in id) name.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' ? c : '_');
            return name.ToString();
        }

        /// <summary>다음에 돌 배치 파일. request.txt 와 줄(requests/)을 통틀어 먼저 들어온 것부터 집는다.</summary>
        private static string NextRequest()
        {
            string pick = File.Exists(RequestFile) ? RequestFile : null;
            DateTime oldest = pick != null ? File.GetLastWriteTime(pick) : DateTime.MaxValue;

            if (!Directory.Exists(QueueDir)) return pick;

            var now = DateTime.Now;
            bool settled = true;

            foreach (string file in Directory.GetFiles(QueueDir, "*.txt"))
            {
                DateTime written = File.GetLastWriteTime(file);
                if (written >= oldest) continue;

                oldest = written;
                pick = file.Replace('\\', '/');
                settled = (now - written).TotalSeconds >= SettleSeconds;
            }

            // 가장 먼저 온 것이 아직 쓰이는 중이면 기다린다 — 그사이 뒤에 온 것을 먼저 돌리면 순서가 뒤집힌다.
            return settled ? pick : null;
        }

        /// <summary>기다리는 배치 수. 세다가 폴더가 사라지는 등으로 실패하면 -1(모름).</summary>
        private static int QueueCount()
        {
            try
            {
                int count = File.Exists(RequestFile) ? 1 : 0;
                if (Directory.Exists(QueueDir)) count += Directory.GetFiles(QueueDir, "*.txt").Length;
                return count;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        // 하루 지난 응답은 읽을 사람이 없다. 지우다 실패해도 배치는 돈다.
        private static void DropOldAnswers()
        {
            try
            {
                if (!Directory.Exists(AnswerDir)) return;

                foreach (string file in Directory.GetFiles(AnswerDir, "*.txt"))
                    if ((DateTime.Now - File.GetLastWriteTime(file)).TotalHours > 24) File.Delete(file);
            }
            catch (Exception)
            {
                // 낡은 응답이 남을 뿐이다.
            }
        }

        /// <summary>이번 배치를 어디서 받았나(request.txt 또는 requests/파일). 응답 첫머리에 적는다.</summary>
        private static string BatchFrom
        {
            get => SessionState.GetString(FromKey, "request.txt");
            set => SessionState.SetString(FromKey, value ?? "request.txt");
        }

        /// <summary>
        /// 그동안 쌓인 콘솔을 보고서에 옮기고 파일을 비운다. 이어달리기마다 비우므로
        /// 각 구간의 로그가 그 구간 응답에 붙는다 — 플레이 중에 난 것도 여기로 들어온다.
        /// </summary>
        private static void AppendConsole(StringBuilder report)
        {
            if (!File.Exists(ConsoleFile)) return;

            string text;

            try
            {
                var file = new FileInfo(ConsoleFile);
                bool cut = file.Length >= ConsoleLimit;

                text = File.ReadAllText(ConsoleFile, Encoding.UTF8);
                File.Delete(ConsoleFile);

                if (text.Length == 0) return;

                report.AppendLine();
                report.AppendLine("# 콘솔");

                foreach (string line in text.Split('\n'))
                {
                    string trimmed = line.TrimEnd('\r');

                    if (trimmed.Length > 0) report.AppendLine("  " + trimmed);
                }

                // 잘린 것을 말하지 않으면 "이게 전부"로 읽힌다.
                if (cut) report.AppendLine($"  … 로그가 {ConsoleLimit / 1024}KB를 넘어 이후는 안 받았습니다.");
            }
            catch (Exception e)
            {
                // 여기서 새면 응답 파일 자체가 안 써져 배치가 조용히 사라진다. 무엇이든 잡고 적는다.
                report.AppendLine();
                report.AppendLine($"# 콘솔 — 읽지 못했습니다({e.GetType().Name}).");
            }
        }

        private static void Flush(StringBuilder report, string tail, bool append)
        {
            AppendConsole(report);

            report.AppendLine();
            report.Append(Tail(tail));

            // 쓰다 던져도 아래 정리는 한다 — 안 하면 status 가 「running」으로 남고 콘솔이 계속 쌓인다.
            try { WriteResponse(report.ToString(), append, BatchId); }
            catch (Exception e) { Debug.LogException(e); }

            // 배치가 끝났으면 이름을 놓는다. 들고 있으면 나중에 배치 밖에서 난 컴파일 오류가
            // 그 이름을 달고 완료 줄을 쓰고, 같은 이름을 다시 쓰는 쪽이 그 낡은 줄을 자기 것으로
            // 읽는다 — 이름을 붙인 이유가 바로 그걸 막으려는 것이었다(2026-09-18 코드 검토).
            if (tail != "완료") return;

            BatchId = string.Empty;

            // 배치가 끝났으니 콘솔도 그만 받는다 — 계속 받으면 다음 배치 응답에 남의 로그가 섞인다.
            BatchActive = false;
        }

        /// <summary>
        /// 첫 줄은 시각(또는 <c>off 시각</c>) 그대로 둔다 — 기다리는 쪽(bridge-wait)이 수정 시각과
        /// 첫 줄만 읽으므로 형식을 안 깬다. 그 아래에 에디터 상태를 <c>키: 값</c> 줄로 적어, 보내기 전에
        /// 사람이 플레이 중인지 볼 수 있게 한다. 꺼져 있으면 상태 줄은 없다(갱신을 안 하니 낡은 값이 된다).
        /// </summary>
        private static void WriteStatus(string prefix = "")
        {
            Directory.CreateDirectory(Root);

            string text = prefix + Stamp();

            if (prefix.Length == 0)
            {
                bool playing = EditorApplication.isPlaying;
                bool changing = EditorApplication.isPlayingOrWillChangePlaymode != playing;

                string play = changing ? (playing ? "exiting" : "entering")
                    : playing ? (EditorApplication.isPaused ? "paused" : "playing")
                    : "edit";

                text += "\nplay: " + play +
                        // 들어가는 중에도 주인을 적는다(사람이 막 누른 플레이를 밖에서 보게). 나오는 중은 끝나는 것이라 "-".
                        "\nplay-by: " + (play == "edit" || play == "exiting" ? "-" : PlayOwned ? "agent" : "human") +
                        "\ncompiling: " + (EditorApplication.isCompiling ? "yes" : "no") +
                        "\nimporting: " + (EditorApplication.isUpdating ? "yes" : "no") +
                        "\nbatch: " + (!BatchActive ? "idle" : ("running " + BatchId).TrimEnd()) +
                        EditorAssets(play) +
                        // 맨 끝에 둔다 — 위 줄들은 전역 훅이 이름과 순서로 읽는다.
                        "\nqueue: " + (QueueCount() is var waiting && waiting >= 0 ? waiting.ToString() : "?") +
                        "\nplay-session: " + (play != "edit" && PlayOwned && PlaySession.Length > 0 ? PlaySession : "-");
            }

            File.WriteAllText(StatusFile, text, Encoding.UTF8);
        }

        /// <summary>
        /// 지금 에디터에 열린 씬과 프리팹 편집 화면. 열린 파일을 밖에서 고치면 다음 refresh 에 "다시 불러올까"
        /// 확인창이 떠 사람이 누를 때까지 브릿지가 멈춘다(2026-11-09 DefenceR) — 고치기 전에 밖에서 보게 한다.
        /// 상태가 앞이고 경로가 뒤다(경로에 빈칸이 있어도 첫 낱말만 떼면 된다).
        /// 전역 훅(~/.claude/hooks/unity-editor-guard.mjs)이 이 줄 이름과 순서를 읽는다 — 바꾸면 훅이 조용히
        /// 안 걸리므로 그쪽도 같이 고친다.
        /// </summary>
        private static string EditorAssets(string play)
        {
            string saved = SessionState.GetString(EditScenesKey, string.Empty);

            return play != "edit" && saved.Length > 0 ? saved : OpenAssets();
        }

        private static string OpenAssets()
        {
            var text = new StringBuilder();

            text.Append("\nscenes: ").Append(SceneManager.sceneCount);

            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);

                string state = !scene.isLoaded ? "unloaded" : scene.isDirty ? "dirty" : "clean";
                string path = string.IsNullOrEmpty(scene.path) ? "(untitled)" : scene.path;

                text.Append("\nscene: ").Append(state).Append(' ').Append(path);
            }

            // 지금 보고 있는 편집 화면 하나만 적는다. 프리팹 안의 프리팹으로 들어가면 바깥 것도 열린 채로 남는데,
            // 그 목록은 유니티가 공개하지 않는다.
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();

            text.Append("\nprefab-stage: ").Append(stage == null ? "-"
                : (stage.scene.isDirty ? "dirty " : "clean ") + stage.assetPath);

            return text.ToString();
        }

        /// <summary>넣는 쪽이 <c>id &lt;토큰&gt;</c>으로 이번 배치 이름을 정한다. 없으면 빈 문자열.</summary>
        private static string ExtractId(string commands) => ExtractLine(commands, "id ");

        /// <summary>배치에서 <c>머리말 값</c> 줄(id·session)의 값. 없으면 빈 문자열.</summary>
        private static string ExtractLine(string commands, string head)
        {
            foreach (string raw in commands.Split('\n'))
            {
                string line = raw.Trim();

                if (!line.StartsWith(head)) continue;

                // 대괄호가 섞이면 읽는 쪽이 줄을 가려낼 때 깨진다.
                return line.Substring(head.Length).Trim().Replace("[", string.Empty).Replace("]", string.Empty);
            }

            return string.Empty;
        }

        private static string Label()
        {
            string id = BatchId;

            return id.Length == 0 ? string.Empty : " [" + id + "]";
        }

        /// <summary>배치 이름을 붙인 끝 줄. 읽는 쪽이 자기가 보낸 배치인지 가릴 수 있게 한다.</summary>
        private static string Tail(string text)
        {
            return "# " + text + Label() + Environment.NewLine;
        }

        private static string Stamp()
        {
            return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
    }
}
