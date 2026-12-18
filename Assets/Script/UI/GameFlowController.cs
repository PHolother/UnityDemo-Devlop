using System.Collections;
using Script.Base.BattleAttribute;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;

/// <summary>
/// 游戏流程（首尾）总控：开始界面 → 战斗 → 胜利 / 死亡结算 → 重开 / 退出。
///
/// 三个界面（用户需求 2026-10-18）：
///   1. 开始界面：开始战斗 / 玩法说明 / 退出游戏，每个选项一个按钮；
///   2. 胜利结算：BOSS 死亡动画播完后，屏幕出现水平黑框，框内金色白边 ENEMY FELLED，下方「退出游戏」；
///   3. 死亡结算：同款黑框，血色 YOU DIED，下方「再打一次」/「退出游戏」。
///
/// 重置口径（Demo 打包后最重要的一条）：
///   每次开始一局（首次点「开始战斗」、死亡后点「再打一次」）都走 <see cref="ReloadRoutine"/>，
///   **整场景异步重载** —— 血量 / 战意 / 失衡 / 体力 / 位置 / 相机 / BOSS 全套 AI 状态
///   全部由 Unity 重新构造，不存在「某个字段忘了复位」的漏网之鱼。
///
/// 自动挂载：本组件由 <see cref="Bootstrap"/>（RuntimeInitializeOnLoadMethod.AfterSceneLoad）
/// 在运行时创建并 DontDestroyOnLoad，**不需要改场景**——工程既有 UI（HUD / 战意环 / 技能图标）
/// 都是运行时代码创建，同一个口径；场景 YAML 手工编辑容易丢值，这条路线最稳。
///
/// 暂停口径：
///   - 开始界面 / 玩法说明：Time.timeScale = 0（世界冻结，玩家不能乱跑、BOSS 不会偷袭）；
///   - 战斗：Time.timeScale = 1；
///   - 胜利 / 死亡结算：保持 1（雨、尸体、场景继续演，只有玩家输入被闸掉）。
///
/// 输入闸门：<see cref="GameplayInputAllowed"/> 是全局唯一开关。PlayerInput 组件禁用之外，
/// PlayerSkill(E) / PlayerUltimateSkill(R) / PlayerMouseLockAndLocked(Esc) 是直读键盘的地方，也会查这个闸门。
/// </summary>
public class GameFlowController : MonoBehaviour
{
    /// <summary>流程状态。</summary>
    public enum FlowState
    {
        Booting,     // 刚创建、还没进任何界面
        Menu,        // 开始界面
        Help,        // 玩法说明
        DebugOptions,// 调试选项（勾选作弊开关）
        Playing,     // 战斗中
        Victory,     // 胜利结算（ENEMY FELLED）
        Death,       // 死亡结算（YOU DIED）
        Transition,  // 转场中（等动画 / 等场景重载）
    }

    /// <summary>全局唯一实例（不存在时返回 null，调用方须判空）。</summary>
    public static GameFlowController Instance { get; private set; }

    /// <summary>是否允许玩法输入：菜单与结算界面为 false。默认 true（本组件未创建时不影响原玩法）。</summary>
    public static bool GameplayInputAllowed { get; private set; } = true;

    // ============================ 可调参数 ============================
    // 注：本组件运行时创建，Inspector 里改不到，直接改下面的默认值即可（与 PlayerHurtVignette 同口径）。

    [Header("标题 / 文案")]
    [Tooltip("开始界面大标题")]
    [SerializeField] private string gameTitle = "WYnightDemo";
    [Tooltip("开始界面副标题")]
    [SerializeField] private string demoLabel = "DEMO";
    [Tooltip("开始界面页脚（版本 / 日期）")]
    [SerializeField] private string versionLabel = "WYnight Demo · 2026-10-23 · v0.1.1";

    [Header("转场")]
    [Tooltip("淡出到黑的时长（秒，unscaled）")]
    [SerializeField] private float fadeOutDuration = 0.30f;
    [Tooltip("从黑淡入的时长（秒，unscaled）")]
    [SerializeField] private float fadeInDuration = 0.55f;
    [Tooltip("整场重载（淡出 + 加载 + 淡入）的看门狗上限（秒）：超时回开始界面，绝不黑屏卡死")]
    [SerializeField] private float reloadTimeout = 30f;
    [Tooltip("胜利结算序列的看门狗上限（秒）：等 Die + 等 clip + 延迟的兜底")]
    [SerializeField] private float victorySequenceTimeout = 45f;
    [Tooltip("死亡结算序列的看门狗上限（秒）")]
    [SerializeField] private float deathSequenceTimeout = 15f;

    [Header("胜利结算（BOSS 死亡）")]
    [Tooltip("BOSS 死亡动画播完后再等多久弹黑框（秒）")]
    [SerializeField] private float victoryDelayAfterBossDeath = 0.45f;
    [Tooltip("等 BOSS 进入 Die 状态的上限（秒）。大招压制期死亡时，倒地演出会延后到压制释放后才播")]
    [SerializeField] private float bossDieStateTimeout = 20f;
    [Tooltip("等 BOSS 倒地动画播完的额外兜底余量（秒，叠在 clip 长度之上）")]
    [SerializeField] private float bossDieClipExtraTimeout = 3f;
    [Tooltip("找不到 BOSS Animator 时的退化等待（秒）")]
    [SerializeField] private float bossDeathFallbackWait = 2f;

    [Header("死亡结算（玩家死亡）")]
    [Tooltip("玩家死亡后等多久弹 YOU DIED（秒）：留出死亡动画的表演时间")]
    [SerializeField] private float deathDelayAfterPlayerDeath = 1.2f;

    [Header("调试")]
    [Tooltip("跳过开始界面直接进战斗（改默认值后生效）")]
    [SerializeField] private bool skipMainMenuForDebug = false;
    [Tooltip("打流程日志")]
    [SerializeField] private bool debugLog = true;

    [Header("调试热键（只在编辑器里生效，打包后自动失效）")]
    [Tooltip("F5 = 玩家即死，F6 = BOSS 即死（快速验证死亡 / 胜利两种结算界面）。" +
             "避开 F7=Debug3CTestMode、F8/F9=CameraDiagnosticProbe、F9=TempCameraToggle")]
    [SerializeField] private bool debugHotkeys = true;

    // ============================ 运行时状态 ============================

    private FlowState state = FlowState.Booting;
    private GameFlowUI ui;

    // 场景重载后要跳过开始界面（「开始战斗」/「再打一次」标记一次）
    private static bool skipMenuOnce;

    // 转场类型（看门狗用：超时后按类型救援，绝不黑屏卡死）
    private enum TransitionKind { None, Reload, Victory, Death }
    private TransitionKind transitionKind = TransitionKind.None;
    private float transitionDeadline;

    // 重载是否已被看门狗/失败路径接管（回开始界面）。
    // 不能复用 transitionKind：sceneLoaded → EnterPlaying 会把 transitionKind 清成 None，
    // ReloadRoutine 若拿它判断就会被误判成「已被接管」而提前 yield break（= 永远不淡入 = 黑屏）。
    private bool reloadAborted;

    // 场景对象引用（每次场景加载后重新绑定；场景重载会把旧对象销毁）
    private Health playerHealth;
    private Health bossHealth;
    private Animator bossAnimator;
    private PlayerInput playerInput;
    private PlayerMove playerMove;
    private BattleAttributes playerAttrs;   // 调试选项：无限体力 / 常驻满战意要写到它下面的 Stamina / BattleWill
    private GameObject playerRoot;          // 调试选项：无限血量要在玩家根物体挂 DebugDamageImmune
    private bool bindWarned;

    // ============================ 对外只读（验证 / 调试） ============================

    public FlowState State { get { return state; } }
    public Health PlayerHealth { get { return playerHealth; } }
    public Health BossHealth { get { return bossHealth; } }
    public GameFlowUI UI { get { return ui; } }

    // =====================================================================
    // 启动
    // =====================================================================

    /// <summary>
    /// 自动创建流程总控（不需要往场景里挂任何东西）。
    /// AfterSceneLoad：首个场景的 Awake 已经跑完（BattleAttributes/Health 引用就绪），
    /// 但 Start 还没跑——在这里把 timeScale 压到 0，世界连一帧都不会动。
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (Instance != null) return;
        var go = new GameObject("[GameFlow]");
        DontDestroyOnLoad(go);
        var flow = go.AddComponent<GameFlowController>();
        flow.Initialize();
    }

    private void Initialize()
    {
        Instance = this;
        state = FlowState.Booting;

        // 复位「跨 Play 会话」可能残留的静态/全局值（编辑器关闭 domain reload 时静态不会清零）
        skipMenuOnce = false;
        GameplayInputAllowed = true;
        Time.timeScale = 1f;
        // 「每次打开游戏调试开关不保留」：编辑器关 domain reload 时静态不会清零，这里显式复位
        GameFlowDebugOptions.ResetAll();

        ui = gameObject.AddComponent<GameFlowUI>();
        ui.Build(this, gameTitle, demoLabel, versionLabel);

        SceneManager.sceneLoaded += OnSceneLoaded;
        BindScene();

        if (skipMainMenuForDebug)
        {
            EnterPlaying(false);
            ui.SetFade(0f);
            var dbgAudio = Script.Audio.AudioManager.Get();   // 跳过开始界面 ⇒ 直接开战，同一步拉起雨声
            if (dbgAudio != null) dbgAudio.StartBattleAudio();
        }
        else
        {
            EnterMenu(true);
        }
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        if (Instance == this) Instance = null;
        GameplayInputAllowed = true;
    }

    // =====================================================================
    // 场景绑定
    // =====================================================================

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (mode != LoadSceneMode.Single) return;
        BindScene();

        if (skipMenuOnce || skipMainMenuForDebug)
        {
            skipMenuOnce = false;
            EnterPlaying(true);
        }
        else
        {
            EnterMenu(false);
        }
    }

    /// <summary>
    /// 绑定玩家 / BOSS 的 Health、Animator、PlayerInput、PlayerMove。
    /// 玩家：Player tag → PlayerMove 兜底；BOSS：Enemy tag → BossAIController 兜底。
    /// </summary>
    private void BindScene()
    {
        playerHealth = null;
        playerInput = null;
        playerMove = null;
        playerAttrs = null;
        playerRoot = null;

        GameObject playerGo = null;
        try { playerGo = GameObject.FindGameObjectWithTag("Player"); } catch (System.Exception) { }
        if (playerGo == null)
        {
            var mv = FindObjectOfType<PlayerMove>(true);
            if (mv != null) playerGo = mv.gameObject;
        }
        if (playerGo != null)
        {
            playerRoot = playerGo;
            playerAttrs = playerGo.GetComponentInChildren<BattleAttributes>(true);
            playerHealth = FindHealth(playerGo);
            playerInput = playerGo.GetComponentInChildren<PlayerInput>(true);
            playerMove = playerGo.GetComponentInChildren<PlayerMove>(true);
        }

        bossHealth = null;
        bossAnimator = null;
        GameObject bossGo = null;
        try { bossGo = GameObject.FindGameObjectWithTag("Enemy"); } catch (System.Exception) { }
        if (bossGo == null)
        {
            var ai = FindObjectOfType<BossAIController>(true);
            if (ai != null) bossGo = ai.gameObject;
        }
        if (bossGo != null) bossHealth = FindHealth(bossGo);

        // 兜底：tag 命中的不是 BOSS 根（或 Health 挂在别处）→ 用 BossAIController 重新定位
        if (bossHealth == null)
        {
            var ai = FindObjectOfType<BossAIController>(true);
            if (ai != null)
            {
                bossGo = ai.gameObject;
                bossHealth = FindHealth(bossGo);
            }
        }

        if (bossHealth != null && bossGo != null)
        {
            bossAnimator = bossHealth.GetComponentInParent<Animator>();
            if (bossAnimator == null) bossAnimator = bossGo.GetComponentInChildren<Animator>(true);
        }

        if ((playerHealth == null || bossHealth == null) && !bindWarned)
        {
            bindWarned = true;
            Debug.LogWarning("[GameFlow] 场景绑定不完整：playerHealth=" + (playerHealth != null)
                + " bossHealth=" + (bossHealth != null) + " playerInput=" + (playerInput != null)
                + "（会每帧重试；若一直为空请检查 Player/Enemy tag 与 BattleAttributes 挂载）");
        }
    }

    private static Health FindHealth(GameObject root)
    {
        if (root == null) return null;
        var attrs = root.GetComponentInChildren<BattleAttributes>(true);
        if (attrs != null && attrs.Health != null) return attrs.Health;
        return root.GetComponentInChildren<Health>(true);
    }

    // =====================================================================
    // 每帧
    // =====================================================================

    private void Update()
    {
        TickDebugHotkeys();

        switch (state)
        {
            case FlowState.Playing:
                TickPlaying();
                break;

            case FlowState.Menu:
            case FlowState.Help:
            case FlowState.DebugOptions:
            case FlowState.Victory:
            case FlowState.Death:
                // 每帧重申：任何玩法脚本把输入/锁/光标改回去都会被立刻纠正
                EnforceNonPlayState();
                TickNonPlayingKeys();
                break;

            case FlowState.Transition:
                // 转场期（等动画 / 等场景加载）同样闸死输入；看门狗超时按类型救援
                EnforceNonPlayState();
                TickTransition();
                break;
        }
    }

    private void TickPlaying()
    {
        // 绑定兜底：场景重载后若绑定失败（极少数时序），这里每帧补一次
        if (playerHealth == null || bossHealth == null) BindScene();

        // 胜利优先：同一帧双方血量都归零时，按「玩家赢了」处理
        if (bossHealth != null && IsDead(bossHealth))
        {
            BeginVictory();
            return;
        }
        if (playerHealth != null && IsDead(playerHealth)) BeginDeath();
    }

    /// <summary>
    /// 编辑器调试热键：F5 玩家即死 / F6 BOSS 即死。
    /// 作用 = 不用真的打完整场就能立刻看到两种结算界面；打包后 Application.isEditor 为 false，自动失效。
    /// 键位避让：F7 = Debug3CTestMode、F8/F9 = CameraDiagnosticProbe、F9 = TempCameraToggle。
    /// </summary>
    private void TickDebugHotkeys()
    {
        if (!debugHotkeys || !Application.isEditor) return;
        if (state != FlowState.Playing || Keyboard.current == null) return;
        if (Keyboard.current.f5Key.wasPressedThisFrame) KillForDebug(playerHealth, "玩家（F5）");
        if (Keyboard.current.f6Key.wasPressedThisFrame) KillForDebug(bossHealth, "BOSS（F6）");
    }

    private static void KillForDebug(Health health, string who)
    {
        if (health == null) return;
        // 注意：BOSS 举盾 / 防御判定会整次免伤（Health.TakeDamage 里先问 IDamageDefender），
        // 这时不能谎报「击杀成功」——如实提示再按一次
        bool applied = health.TakeDamage(999999);
        if (applied) Debug.Log("[GameFlow][DEBUG] 热键击杀：" + who);
        else Debug.LogWarning("[GameFlow][DEBUG] 热键未生效（目标处于格挡/防御免伤）：" + who + "，请再按一次");
    }

    private void TickNonPlayingKeys()
    {
        if (Keyboard.current == null) return;
        if (!Keyboard.current.escapeKey.wasPressedThisFrame) return;
        if (state == FlowState.Help) CloseHelp();
        else if (state == FlowState.DebugOptions) CloseDebugOptions();
    }

    private static bool IsDead(Health health)
    {
        if (health == null) return false;
        return health.IsDead() || health.GetCurrentHealth() <= 0;
    }

    // =====================================================================
    // 状态切换
    // =====================================================================

    private void EnterMenu(bool immediate)
    {
        state = FlowState.Menu;
        transitionKind = TransitionKind.None;
        GameplayInputAllowed = false;
        Time.timeScale = 0f;                 // 菜单期冻结世界（玩家不会乱跑 / 不会被偷袭）
        EnforceNonPlayState();

        ui.HideEndScreens();
        ui.HideHelp();
        ui.HideDebugOptions();
        ui.ShowMainMenu();

        // 回到开始界面必须静音：雨声只能在战斗里下（转场失败救援等异常路径的兜底）
        var menuAudio = Script.Audio.AudioManager.Get();
        if (menuAudio != null) menuAudio.StopBattleAudio();

        if (immediate) ui.SetFade(1f);       // 首次进入：从全黑淡入
        ui.FadeTo(0f, fadeInDuration);
        if (debugLog) Debug.Log("[GameFlow] 进入开始界面（世界已冻结）");
    }

    private void EnterPlaying(bool fromReload)
    {
        BindScene();

        state = FlowState.Playing;
        transitionKind = TransitionKind.None;
        Time.timeScale = 1f;
        GameplayInputAllowed = true;

        ui.HideMainMenu();
        ui.HideHelp();
        ui.HideEndScreens();
        ui.SetSceneHudVisible(true);   // 结算时被藏起来的场景 HUD（血条 / 失衡条 / 战意环）恢复

        SetPlayerInputEnabled(true);
        SetPlayerMoveLocked(false);
        LockCursor(true);

        // 调试选项：开局这一刻把勾选的作弊项落到本场景对象上（未勾选的一律不动 ⇒ 与原版逐字节一致）
        ApplyDebugOptions();

        if (debugLog) Debug.Log("[GameFlow] 进入战斗" + (fromReload ? "（场景已重载 ⇒ 已完整重置）" : ""));
    }

    /// <summary>菜单 / 结算界面每帧重申：禁输入、锁移动、放开光标；菜单期额外重申世界冻结。</summary>
    private void EnforceNonPlayState()
    {
        GameplayInputAllowed = false;
        SetPlayerInputEnabled(false);
        SetPlayerMoveLocked(true);
        if (Cursor.lockState != CursorLockMode.None || !Cursor.visible) LockCursor(false);
        // 只冻结「还没开局」的两态；结算界面要保留 1（雨/尸体继续演）。
        // 重申是为了防外部（如 3C 测试模式 RestoreTestMode）把 timeScale 写回 1。
        if (state == FlowState.Menu || state == FlowState.Help || state == FlowState.DebugOptions) Time.timeScale = 0f;
    }

    private void SetPlayerInputEnabled(bool enabled)
    {
        if (playerInput != null && playerInput.enabled != enabled) playerInput.enabled = enabled;
    }

    private void SetPlayerMoveLocked(bool locked)
    {
        if (playerMove == null) return;
        playerMove.SetAttackLock(locked);
        playerMove.SetHurtLock(locked);
        playerMove.SetGuardLock(locked);
        if (locked)
        {
            playerMove.ResetMoveSpeed();
            // ★2026-10-20 修 BUG：结算/菜单只禁用了 PlayerInput 组件，最后一次读取的方向键会残留在
            // PlayerMove 里 ⇒ 玩家"原地跑步"。这里把输入也清零，角色自然减速回待机。
            playerMove.ClearMoveInput();
        }
    }

    private static void LockCursor(bool locked)
    {
        try
        {
            Cursor.lockState = locked ? CursorLockMode.Locked : CursorLockMode.None;
            Cursor.visible = !locked;
        }
        catch (System.Exception) { }
    }

    // =====================================================================
    // 转场看门狗（B1：LoadSceneAsync 异常/超时绝不能变成「全黑 + 无按钮」死锁）
    // =====================================================================

    /// <summary>进入转场并挂上看门狗：超时后按类型救援（重载 → 回开始界面；结算 → 直接弹框）。</summary>
    private void BeginTransition(TransitionKind kind, float timeout)
    {
        state = FlowState.Transition;
        transitionKind = kind;
        transitionDeadline = Time.unscaledTime + Mathf.Max(0.5f, timeout);
    }

    /// <summary>
    /// 转场看门狗：Transition 状态在 Update 的 switch 里有分支，任何协程意外终止都能被这里救回。
    /// （旧实现把 Transition 的唯一出口放在协程体内，加载抛异常就永远全黑。）
    /// </summary>
    private void TickTransition()
    {
        if (Time.unscaledTime < transitionDeadline) return;

        TransitionKind timedOut = transitionKind;
        transitionKind = TransitionKind.None;
        Debug.LogError("[GameFlow] 转场超时（" + timedOut + "）：执行救援，避免黑屏 / 无按钮卡死");

        switch (timedOut)
        {
            case TransitionKind.Reload:
                ReloadFailed("转场超时");
                break;
            case TransitionKind.Victory:
                GameplayInputAllowed = false;
                EnforceNonPlayState();
                LockCursor(false);
                state = FlowState.Victory;
                ui.ShowVictory();
                ui.SetSceneHudVisible(false);
                break;
            case TransitionKind.Death:
                GameplayInputAllowed = false;
                EnforceNonPlayState();
                LockCursor(false);
                state = FlowState.Death;
                ui.ShowDeath();
                ui.SetSceneHudVisible(false);
                break;
            default:
                EnterMenu(true);
                break;
        }
    }

    /// <summary>重载失败统一回退：回开始界面（有按钮可点，绝不卡黑屏）。</summary>
    private void ReloadFailed(string reason)
    {
        reloadAborted = true;
        Debug.LogError("[GameFlow] 场景重载失败/超时（" + reason + "）：回到开始界面。" +
                       "提示：当前场景必须加入 Build Settings（File > Build Settings），否则无法重开。");
        skipMenuOnce = false;
        transitionKind = TransitionKind.None;
        Time.timeScale = 1f;
        EnterMenu(true);
    }

    // =====================================================================
    // 结算：胜利
    // =====================================================================

    private void BeginVictory()
    {
        if (state != FlowState.Playing) return;
        BattleLog.RoundEnd("BOSS_DEATH");   // 探针：一局结束（素材时间轴收口）

        // 立刻闸死输入：BOSS 死后还要等倒地动画（最长数十秒），这期间不能让玩家再放技能/大招
        BeginTransition(TransitionKind.Victory, victorySequenceTimeout);
        GameplayInputAllowed = false;
        EnforceNonPlayState();
        LockCursor(false);

        if (debugLog) Debug.Log("[GameFlow] BOSS 已被击败：等死亡动画播完 → 胜利结算");
        StartCoroutine(VictoryRoutine());
    }

    private IEnumerator VictoryRoutine()
    {
        yield return WaitBossDeathAnimation();
        yield return WaitUnscaled(victoryDelayAfterBossDeath);
        if (transitionKind != TransitionKind.Victory) yield break;   // 看门狗已接管 / 被打断

        transitionKind = TransitionKind.None;
        GameplayInputAllowed = false;
        EnforceNonPlayState();
        LockCursor(false);

        state = FlowState.Victory;
        ui.ShowVictory();
        ui.SetSceneHudVisible(false);
        if (debugLog) Debug.Log("[GameFlow] 胜利结算：ENEMY FELLED");
    }

    /// <summary>
    /// 等 BOSS 倒地动画播完。
    /// 阶段一：等进入 Die 状态（大招压制期死亡时，倒地要等压制释放后才播，所以上限 bossDieStateTimeout=20s）；
    /// 阶段二：等这条 clip 播完（normalizedTime &gt;= 1；非循环 clip 播完停在 1），
    ///         另按 clip 长度 + 余量兜底，避免循环 clip 或动画机异常时永远等不到。
    /// </summary>
    private IEnumerator WaitBossDeathAnimation()
    {
        Animator anim = bossAnimator;
        if (anim == null)
        {
            if (debugLog) Debug.LogWarning("[GameFlow] 未找到 BOSS Animator：退化为固定等待 " + bossDeathFallbackWait + "s");
            yield return WaitUnscaled(bossDeathFallbackWait);
            yield break;
        }

        int dieHash = Animator.StringToHash("Die");
        float start = Time.unscaledTime;
        bool entered = false;
        while (Time.unscaledTime - start < bossDieStateTimeout)
        {
            if (anim == null) yield break;
            if (anim.GetCurrentAnimatorStateInfo(0).shortNameHash == dieHash) { entered = true; break; }
            yield return null;
        }
        if (!entered)
        {
            if (debugLog) Debug.LogWarning("[GameFlow] 等不到 BOSS 的 Die 状态（超时 " + bossDieStateTimeout + "s）：直接弹胜利结算");
            yield break;
        }

        float clipLength = 0f;
        var clipInfos = anim.GetCurrentAnimatorClipInfo(0);
        if (clipInfos != null && clipInfos.Length > 0 && clipInfos[0].clip != null) clipLength = clipInfos[0].clip.length;

        float limit = Mathf.Max(clipLength, 0.1f) + Mathf.Max(0.1f, bossDieClipExtraTimeout);
        float t0 = Time.unscaledTime;
        while (Time.unscaledTime - t0 < limit)
        {
            if (anim == null) yield break;
            AnimatorStateInfo info = anim.GetCurrentAnimatorStateInfo(0);
            if (info.shortNameHash == dieHash && info.normalizedTime >= 1f) break;
            yield return null;
        }
        if (debugLog)
        {
            Debug.Log(string.Format("[GameFlow] BOSS 倒地动画完成（clip={0:0.00}s，等待 {1:0.00}s）",
                clipLength, Time.unscaledTime - t0));
        }
    }

    // =====================================================================
    // 结算：死亡
    // =====================================================================

    private void BeginDeath()
    {
        if (state != FlowState.Playing) return;
        BattleLog.RoundEnd("PLAYER_DEATH");   // 探针：一局结束（素材时间轴收口）

        // 立刻闸死输入：Health.Die 只禁用名字含 move/ai/controller 的组件，
        // PlayerAttack/PlayerSkill/PlayerUltimateSkill 仍活着 —— 这里必须马上关闸
        BeginTransition(TransitionKind.Death, deathSequenceTimeout);
        GameplayInputAllowed = false;
        EnforceNonPlayState();
        LockCursor(false);

        if (debugLog) Debug.Log("[GameFlow] 玩家死亡：等 " + deathDelayAfterPlayerDeath + "s → YOU DIED");
        StartCoroutine(DeathRoutine());
    }

    private IEnumerator DeathRoutine()
    {
        yield return WaitUnscaled(deathDelayAfterPlayerDeath);
        if (transitionKind != TransitionKind.Death) yield break;

        transitionKind = TransitionKind.None;
        GameplayInputAllowed = false;
        EnforceNonPlayState();
        LockCursor(false);

        state = FlowState.Death;
        ui.ShowDeath();
        ui.SetSceneHudVisible(false);
        if (debugLog) Debug.Log("[GameFlow] 死亡结算：YOU DIED");
    }

    // =====================================================================
    // 按钮入口（开始界面 / 结算界面）
    // =====================================================================

    /// <summary>开始界面「开始战斗」：重载场景后直接开战（= 从零重置）。</summary>
    public void StartBattle()
    {
        if (state != FlowState.Menu) return;
        if (debugLog) Debug.Log("[GameFlow] 选项：开始战斗 → 重载场景（保证完整重置）");
        StartCoroutine(ReloadRoutine());
    }

    /// <summary>死亡界面「再打一次」：重载场景后直接开战（= 从零重置）。</summary>
    public void RetryBattle()
    {
        if (state != FlowState.Death) return;
        if (debugLog) Debug.Log("[GameFlow] 选项：再打一次 → 重载场景（保证完整重置）");
        StartCoroutine(ReloadRoutine());
    }

    /// <summary>开始界面「玩法说明」。</summary>
    public void OpenHelp()
    {
        if (state != FlowState.Menu) return;
        state = FlowState.Help;
        ui.ShowHelp();
        if (debugLog) Debug.Log("[GameFlow] 选项：玩法说明");
    }

    /// <summary>玩法说明「返回」（Esc 同样生效）。</summary>
    public void CloseHelp()
    {
        if (state != FlowState.Help) return;
        state = FlowState.Menu;
        ui.HideHelp();
        ui.ShowMainMenu();
        ui.FadeTo(0f, 0f);
    }

    /// <summary>开始界面「调试选项」：四个作弊开关（状态在 GameFlowDebugOptions，进战斗时生效）。</summary>
    public void OpenDebugOptions()
    {
        if (state != FlowState.Menu) return;
        state = FlowState.DebugOptions;
        ui.ShowDebugOptions();
        if (debugLog) Debug.Log("[GameFlow] 选项：调试选项（当前：" + GameFlowDebugOptions.Describe() + "）");
    }

    /// <summary>调试选项「返回」（Esc 同样生效）。</summary>
    public void CloseDebugOptions()
    {
        if (state != FlowState.DebugOptions) return;
        state = FlowState.Menu;
        ui.HideDebugOptions();
        ui.ShowMainMenu();
        ui.FadeTo(0f, 0f);
        if (debugLog) Debug.Log("[GameFlow] 调试选项已确认：" + GameFlowDebugOptions.Describe());
    }

    /// <summary>
    /// 把「调试选项」里勾选的作弊项落到**当前这一局**的场景对象上。
    /// 未勾选的项一律不动 ⇒ 不勾选时行为与改动前逐字节一致；四项互不依赖，可任意组合共存。
    /// 场景重载后新对象需要重新应用，所以本方法在 EnterPlaying 里调用（每次开局一次）。
    /// </summary>
    private void ApplyDebugOptions()
    {
        if (!GameFlowDebugOptions.Any) return;

        // ① BOSS 无 AI = 纯摆设（用户 2026-10-23 口径：NoticePlayer 也不能触发、不要 BGM）：
        //    · BossAIController      → 不决策 / 不移动 / 不出招
        //    · NoticePlayer          → 不进战（不拔刀、不转身、不触发战斗 BGM）
        //    · BossDefenseController → 不举盾 / 不反击（否则正面砍三下它会反击，就不是摆设了）
        //    受击盒 + Animator 保持开启 ⇒ 玩家照样能砍、能打失衡、能打死并弹胜利结算（纯沙包）。
        if (GameFlowDebugOptions.BossNoAI)
        {
            var ai = FindObjectOfType<BossAIController>(true);
            if (ai != null)
            {
                ai.enabled = false;
                if (debugLog) Debug.Log("[GameFlow][调试] BOSS 无 AI：BossAIController 已关闭");
            }
            else
            {
                Debug.LogWarning("[GameFlow][调试] 未找到 BossAIController：BOSS 无 AI 可能未完全生效");
            }

            var notice = FindObjectOfType<NoticePlayer>(true);
            if (notice != null)
            {
                notice.enabled = false;
                if (debugLog) Debug.Log("[GameFlow][调试] BOSS 无 AI：NoticePlayer 已关闭（不进战、不响战斗 BGM）");
            }

            var defense = FindObjectOfType<BossDefenseController>(true);
            if (defense != null)
            {
                defense.enabled = false;
                if (debugLog) Debug.Log("[GameFlow][调试] BOSS 无 AI：BossDefenseController 已关闭（不举盾/不反击）");
            }

            // 保险：万一 BGM 已经被拉起（上一帧 NoticePlayer 抢跑 / 场景里已有播放），停掉；环境雨声保留
            var audio = Script.Audio.AudioManager.Get();
            if (audio != null) audio.StopBattleBgm();
        }

        // ② 玩家无限血量：在玩家根物体挂 IDamageImmune（Health 扣血前问父链 ⇒ 整次伤害被忽略）
        if (GameFlowDebugOptions.PlayerInvincible && playerRoot != null)
        {
            if (playerRoot.GetComponent<DebugDamageImmune>() == null)
            {
                playerRoot.AddComponent<DebugDamageImmune>();
                if (debugLog) Debug.Log("[GameFlow][调试] 玩家无限血量：已挂 DebugDamageImmune");
            }
        }

        // ③ 玩家无限体力
        if (GameFlowDebugOptions.PlayerInfiniteStamina && playerAttrs != null && playerAttrs.Stamina != null)
        {
            playerAttrs.Stamina.SetDebugInfiniteStamina(true);
            if (debugLog) Debug.Log("[GameFlow][调试] 玩家无限体力：已开启");
        }

        // ④ 玩家常驻满战意（复用 BattleWill 既有的「固定 200%」调试通道）
        if (GameFlowDebugOptions.PlayerAlwaysFullWill && playerAttrs != null && playerAttrs.BattleWill != null)
        {
            playerAttrs.BattleWill.SetDebugForceFullWill(true);
            if (debugLog) Debug.Log("[GameFlow][调试] 玩家常驻满战意：已开启（固定 200%）");
        }

        Debug.Log("[GameFlow][调试] 本局生效：" + GameFlowDebugOptions.Describe());
    }

    /// <summary>退出游戏（编辑器下停止 Play，打包后 Application.Quit）。</summary>
    public void QuitGame()
    {
        if (debugLog) Debug.Log("[GameFlow] 选项：退出游戏");
        GameplayInputAllowed = false;
#if UNITY_EDITOR
        UnityEditor.EditorApplication.isPlaying = false;
#else
        Application.Quit();
#endif
    }

    // =====================================================================
    // 重载 / 重置
    // =====================================================================

    /// <summary>
    /// 重载当前场景 = 完整重置，并直接进入战斗（跳过开始界面）。
    /// 「开始战斗」与「再打一次」共用这一条路径，保证「每次开局都重置」只有一处实现。
    /// </summary>
    private IEnumerator ReloadRoutine()
    {
        if (state == FlowState.Transition) yield break;
        reloadAborted = false;
        BeginTransition(TransitionKind.Reload, reloadTimeout);
        GameplayInputAllowed = false;
        EnforceNonPlayState();
        LockCursor(false);

        // 1) 淡出到全黑（unscaled：菜单期 timeScale=0 也能推进）
        ui.FadeTo(1f, fadeOutDuration);
        while (ui.IsFading) yield return null;
        if (reloadAborted) yield break;   // 看门狗已接管

        // 2) 时间缩放复位：菜单期的 0、顿帧（BossDefenseController）残留的 0.1
        //    都不能带进新场景——新开局必须是正常速度。
        Time.timeScale = 1f;
        skipMenuOnce = true;

        // 3) 异步重载当前场景（加载调用必须包 try：异常会让协程直接终止）
        Scene active = SceneManager.GetActiveScene();
        if (!active.IsValid())
        {
            ReloadFailed("当前场景无效");
            yield break;
        }

        AsyncOperation op = null;
        try
        {
            op = active.buildIndex >= 0
                ? SceneManager.LoadSceneAsync(active.buildIndex, LoadSceneMode.Single)
                : SceneManager.LoadSceneAsync(active.name, LoadSceneMode.Single);
        }
        catch (System.Exception e)
        {
            ReloadFailed("LoadSceneAsync 抛异常：" + e.Message);
            yield break;
        }

        if (op == null)
        {
            ReloadFailed("LoadSceneAsync 返回 null（场景不在 Build Settings？）");
            yield break;
        }

        while (!op.isDone)
        {
            if (reloadAborted) yield break;   // 看门狗已接管
            yield return null;
        }
        if (debugLog) Debug.Log("[GameFlow] 场景加载完成（" + active.name + "）");
        yield return null;   // 让新场景 Start 跑完一帧（Health 开局满血对齐、UI 初始化等）
        if (reloadAborted) yield break;       // 期间被看门狗救援（回菜单）

        // 兜底：若 sceneLoaded 回调没把状态推进（异常场景），这里强制进战斗
        if (state != FlowState.Playing)
        {
            Debug.LogWarning("[GameFlow] sceneLoaded 未推进状态，兜底进入战斗");
            skipMenuOnce = false;
            EnterPlaying(true);
        }
        transitionKind = TransitionKind.None;

        // 4) 从黑淡入
        ui.FadeTo(0f, fadeInDuration);
        while (ui.IsFading) yield return null;

        // 5) 雨声 / BGM：只在「黑屏结束、场景完全显现」的这一刻拉起（用户 2026-10-18 定）
        //    新场景里的 AudioManager 默认静音（playAmbientOnStart=false），避免开始界面就漏雨声。
        var battleAudio = Script.Audio.AudioManager.Get();
        if (battleAudio != null) battleAudio.StartBattleAudio();

        if (debugLog) Debug.Log("[GameFlow] 重置完成：新一局开始（雨声已在淡入结束时拉起）");
    }

    private static IEnumerator WaitUnscaled(float seconds)
    {
        float end = Time.unscaledTime + Mathf.Max(0f, seconds);
        while (Time.unscaledTime < end) yield return null;
    }
}
