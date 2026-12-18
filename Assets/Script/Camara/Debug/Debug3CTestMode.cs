using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// 3C 相机测试模式 —— 把 BOSS 战临时变成一台"走位采样小游戏"。
///
/// 【它做什么】
///   开启后：① BOSS 失去 AI（并冻结动画，位置朝向可复现）；② 玩家与 BOSS 被瞬移到固定起点；
///   ③ 场景里出现竖直光柱 + 地面圆环 + 屏幕编号（节点标记）与贴地引导线（带箭头方向）；
///   ④ 走到节点 / 走完一段 / 全部走完都有屏幕提示，告诉你"该按 F8/F9 了、预期看什么"。
///   关闭后：所有被压制的东西**完整还原**（组件 enabled、Animator 速度/根运动、时间缩放、
///   玩家/BOSS 位姿），幂等，可反复开关。
///
/// 【它不做什么】
///   不实现任何新相机算法；不修改 CameraDiagnosticProbe（F8 记录 / F9 打标记+截图仍由它负责）。
///   本脚本只搭测试台、给提示、并把"到达节点"写进 Temp/CameraProbe/test3c_nodes_*.csv 便于对表。
///
/// 【使用】
///   1. 组件挂在场景里的常驻物体上（本项目已挂在 CameraProbe 上）。
///   2. Play 后按【F7】进入 / 退出 3C 测试模式（Inspector 的 testModeOn 勾选框同样有效）。
///   3. 按屏幕底部提示走完六段路线。F8 = 开始/停止记录，F9 = 打标记 + 截图。
///   4. 数据在 Temp/CameraProbe/（probe_*.csv / shot_*.png / test3c_nodes_*.csv）。
///
/// 【坐标来源】测试区选在 (-20, 0, ·)：Floor 是 y=0 的 300×300 大平地，
///   场景里唯一的障碍物 Cube 在 (3.38, 2, 0)，距测试区 > 20m，不会干扰走位与相机碰撞。
///
/// 【实机（打包后）】整个组件自动失效：F7 热键不起作用、不瞬移任何物体、不画任何屏幕提示。
/// 编辑器里也只有「进入测试模式后」才绘制提示面板，未开启时屏幕保持干净。
/// </summary>
[DefaultExecutionOrder(500)]
public class Debug3CTestMode : MonoBehaviour
{
    // ==================================================================================
    //  数据模型
    // ==================================================================================

    [System.Serializable]
    public class C3Node
    {
        [Tooltip("节点编号（显示在屏幕提示与场景标记旁），例如 A1 / C3")]
        public string id = "N1";

        [Tooltip("节点世界坐标（本场景地面 y=0）。相邻节点的间距必须大于 2×到达半径，否则会卡住")]
        public Vector3 position;

        [Tooltip("到达判定半径（米）：玩家进入此半径即判定到点。相邻节点间距 > 2×该值时才不会互相吞掉")]
        public float arriveRadius = 0.7f;

        [Tooltip("到点后要做什么（显示在屏幕提示里，含 F8/F9 提示）")]
        [TextArea(2, 6)] public string todo = "";

        [Tooltip("到点后预期观察什么（显示在屏幕提示里）")]
        [TextArea(2, 6)] public string expect = "";
    }

    [System.Serializable]
    public class C3Segment
    {
        [Tooltip("段名，例如 A：正对站立基线（5m）")]
        public string title = "A";

        [Tooltip("本段路线说明（常驻显示在屏幕提示里）")]
        [TextArea(1, 3)] public string routeHint = "";

        [Tooltip("进入本段时强制锁定目标。false = 强制解除锁定 + 挡住自动索敌（自由相机）")]
        public bool lockOn = false;

        [Tooltip("本段节点，按行走顺序排列")]
        public C3Node[] nodes = new C3Node[0];

        [Tooltip("本段完成后提示的『下一段入口』说明")]
        [TextArea(1, 3)] public string nextEntryHint = "";
    }

    // ==================================================================================
    //  ① 开关
    // ==================================================================================

    [Header("① 开关")]
    [Tooltip("进入 / 退出 3C 测试模式（Play 中勾选或按热键都有效）")]
    [SerializeField] private bool testModeOn = false;

    [Tooltip("运行时切换热键。默认 F7，与 CameraDiagnosticProbe 的 F8（记录）/ F9（打标记）不冲突")]
    [SerializeField] private Key toggleKey = Key.F7;

    // ==================================================================================
    //  ② 起止位姿
    // ==================================================================================

    [Header("② 起止位姿（实测：Floor 是 y=0 的 300×300 大平地）")]
    [Tooltip("开启时玩家被瞬移到的位置（= A1 节点）。玩家朝向 yaw=0 即面向世界 +Z 的 BOSS")]
    [SerializeField] private Vector3 playerStartPosition = new Vector3(-20f, 0f, 0f);

    [Tooltip("开启时玩家朝向（度）。0 = 面向世界 +Z")]
    [SerializeField] private float playerStartYaw = 0f;

    [Tooltip("开启时 BOSS 被瞬移到的位置。y=0.14 是 BOSS 根在平地上的站立高度（沿用场景原值）")]
    [SerializeField] private Vector3 bossTestPosition = new Vector3(-20f, 0.14f, 5f);

    [Tooltip("开启时 BOSS 朝向（度）。180 = 面向 -Z，正对玩家")]
    [SerializeField] private float bossTestYaw = 180f;

    [Tooltip("关闭时把玩家 / BOSS 恢复到开启前的位姿。开启后 BOSS 会自动回到距玩家 50m 的原位（项目既有约定）")]
    [SerializeField] private bool restoreOriginalTransforms = true;

    [Tooltip("关闭时把 FreeLook 的环绕角度（m_XAxis / m_YAxis）也还原。\n" +
             "F 段的锁定取景接管会拧镜头，不还原的话退出后朝向会停在测试结束的角度，不满足『关闭后与开启前完全一致』")]
    [SerializeField] private bool restoreCameraOrbit = true;

    [Tooltip("开启时把 FreeLook 的水平环绕角（m_XAxis）归零，保证 camYaw 基线是 0°。\n" +
             "transverseDist = R·sin(θ − camYaw)，若带着进入前的视角角度，θ=0 那一点会被整体压掉\n" +
             "（实测残留 9.4° 时 R=5m 的 transverse 少了 0.82m，即 −82%）。\n" +
             "退出时仍按 restoreCameraOrbit 还原成进入前的角度，所以不影响『关闭后完全一致』。")]
    [SerializeField] private bool resetOrbitYawOnEntry = true;

    [Tooltip("开启时把 FreeLook 的俯仰角（m_YAxis）也固定到 orbitPitchOnEntry，保证每一轮的相机高度/俯仰基线一致。\n" +
             "不固定时俯仰会沿用进入前鼠标留下的值——实测两轮 camY 差 0.5m、目标竖向 NDC 差 0.12，两轮数据无法对比。\n" +
             "退出时仍按 restoreCameraOrbit 还原。")]
    [SerializeField] private bool resetOrbitPitchOnEntry = true;

    [Tooltip("上面那个固定俯仰值（0~1）。0.5 = PlayerCameraReset.Start() 进 Play 时的默认值")]
    [SerializeField] private float orbitPitchOnEntry = 0.5f;

    // ==================================================================================
    //  ③ 压制项
    // ==================================================================================

    [Header("③ 压制项（关闭测试模式时逐项还原）")]
    [Tooltip("压制 BOSS 行为脚本：BossAIController / BossDefenseController / NoticePlayer / IfSlashBackAfterAttack / GreatSwordComboEvents")]
    [SerializeField] private bool suppressBossAI = true;

    [Tooltip("冻结 BOSS 动画：关掉根运动（applyRootMotion）+ 速度归零。否则 BOSS 会在待机动画里被根运动推着走，位置不可复现")]
    [SerializeField] private bool freezeBossAnimation = true;

    [Tooltip("冻结前先把 BOSS 切到 Idle 姿态（比冻结在一次出招中途更好看、更好读数）。找不到该 State 时自动跳过")]
    [SerializeField] private bool freezeBossInIdle = true;

    [Tooltip("找冻结用的 BOSS 待机 State 名（BossAI.controller 顶层 Layer 0 的默认态就是 Idle）")]
    [SerializeField] private string bossIdleStateName = "Idle";

    [Tooltip("压制 CameraShakeController（命中震屏会污染相机数据）")]
    [SerializeField] private bool suppressCameraShake = true;

    [Tooltip("压制 HitstopManager（卡肉会改 Animator.speed 并冻结玩家逻辑）。压制时会先取消进行中的卡肉，避免动画永久卡住")]
    [SerializeField] private bool suppressHitstop = true;

    [Tooltip("压制命中特效 / 刀光（PlayerHitVFX / SwordSlashController / PlayerParryVFX）。测试只关心相机几何，减少画面干扰")]
    [SerializeField] private bool suppressCombatVFX = true;

    [Tooltip("隐藏 BOSS 血量 / 失衡 UI（只 SetActive(false)，随时还原；不改 Canvas 结构）")]
    [SerializeField] private bool suppressBossUI = true;

    [Tooltip("压制 PlayerCameraReset 的锁定取景修正（三套接管全停；中键重置与 Y 轴钳制保留）。\n" +
             "ON（默认，交接提示词要求）：六段都记录【未被取景修正干预】的原始相机行为，F 段与 C 段同几何——用来确认压制干净，并作为对照。\n" +
             "OFF：F 段（锁定段）保留现有锁定取景修正，用来观察它当前的真实表现。建议第一轮用 ON，第二轮把它关掉补采一次 F 段。")]
    [SerializeField] private bool suppressLockFraming = true;

    [Tooltip("掐断鼠标转视角：把 FreeLook 的 X/Y 轴 MaxSpeed 置 0（退出还原）。\n" +
             "不掐断时，入场归零后一次极小的鼠标微动就会把基线推走——实测第二轮入场 0.28s 后 camYaw 从 0.0 漂到 −2.7° 并整轮不动，\n" +
             "transverse 因此被整体加了 +0.235·(T_z/5) 的偏置。")]
    [SerializeField] private bool freezeLookInput = true;

    [Tooltip("压制 BOSS 的 CharacterController（含把根 Rigidbody 设 kinematic）：\n" +
             "否则玩家走过去会把 BOSS 顶走——实测 C→D 段 BOSS 被顶了 (−20,0.14,5.000) → (−19.989,0.080,5.108)，节点坐标不再可复现。\n" +
             "副作用：玩家不再被 BOSS 挡住（走位反而更好走）。测试期间 AI 已停，禁用 CC 不会让 BOSS 移动。")]
    [SerializeField] private bool suppressBossController = true;

    // ==================================================================================
    //  ④ 标记与引导
    // ==================================================================================

    [Header("④ 标记与引导")]
    [Tooltip("只在【当前段】显示标记与引导线：光柱 / 圆环 / 屏幕编号 / 本段路线。\n" +
             "开启时，已完成的段与未开始的段一律隐藏——避免刚进测试模式就满屏节点和线。")]
    [SerializeField] private bool showOnlyCurrentSegment = true;

    [Tooltip("为每个节点画竖直光柱 + 地面圆环")]
    [SerializeField] private bool showMarkers = true;

    [Tooltip("在地面画整条路线的引导线，并在每段腿上加方向箭头")]
    [SerializeField] private bool showGuideLines = true;

    [Tooltip("在屏幕上给每个节点画编号（永远正对镜头，远处也能认）")]
    [SerializeField] private bool showScreenLabels = true;

    [Tooltip("光柱高度（米）")]
    [SerializeField] private float beamHeight = 3.2f;

    [Tooltip("地面圆环半径（米）")]
    [SerializeField] private float ringRadius = 0.6f;

    // ==================================================================================
    //  ⑤ 提示
    // ==================================================================================

    [Header("⑤ 提示")]
    [Tooltip("显示底部任务提示 HUD 与段完成横幅（仅编辑器、且只在进入测试模式后显示；打包后永不显示）")]
    [SerializeField] private bool showHud = true;

    // ==================================================================================
    //  ⑤2 自动保存（免按 F9）
    // ==================================================================================

    [Header("⑤2 自动保存（免按 F9）")]
    [Tooltip("抵达节点并站定后自动打关键帧：截图 + probe 的 MARK 行 + 节点表 saved 行。\n" +
             "开启后不用再按 F9（F9 保留，可随时手动补打一帧）。")]
    [SerializeField] private bool autoSaveOnArrive = true;

    [Tooltip("判定「已站定」的速度阈值（米/秒）")]
    [SerializeField] private float autoSaveSettleSpeed = 0.3f;

    [Tooltip("需要连续低于阈值多久（秒）才算站定——避免把还在走动的瞬间存成关键帧")]
    [SerializeField] private float autoSaveSettleTime = 0.35f;

    [Tooltip("最长等待（秒）：到点后一直不停下（例如直接穿过去）也会在此时限后强制保存")]
    [SerializeField] private float autoSaveTimeout = 3f;

    [Tooltip("进入测试模式后至少等这么久（秒）才允许自动保存。\n" +
             "用来避开「瞬移 + 环绕角归零 + 相机同步」的过渡帧——A1 是 θ=0 的基线点，\n" +
             "必须等到相机稳定下来再落盘，否则第一个关键帧就是脏的。")]
    [SerializeField] private float autoSaveMinDelay = 1f;

    [Tooltip("进入测试模式自动开始记录 / 退出自动停止（免按 F8）。关闭后仍可用 F8 手动控制")]
    [SerializeField] private bool autoControlProbeRecording = true;

    // ==================================================================================
    //  ⑥ 测试编排（六段路线）
    // ==================================================================================

    [Header("⑥ 测试编排（六段路线，实测坐标）")]
    [Tooltip("按行走顺序排列的六段。每段节点按顺序走，进到节点半径内即判定到点")]
    [SerializeField]
    private C3Segment[] segments = new C3Segment[]
    {
        // ---------------------------------------------------------------- A
        new C3Segment
        {
            title = "A：正对 BOSS 站立不动（5m）",
            lockOn = false,
            routeHint = "原地站定，不需要移动。玩家与 BOSS 相距 5m，两人都应在画面里。",
            nextEntryHint = "B 段入口：从 A1 按住【D】向右（相机右侧）侧移 1.5m 就是 B1。",
            nodes = new C3Node[]
            {
                new C3Node
                {
                    id = "A1",
                    position = new Vector3(-20f, 0f, 0f),
                    todo = "站定别动。\n" +
                           "① 按【F8】开始记录（屏幕左上会出现 ● REC）。\n" +
                           "② 对准 BOSS 静止站 2~3 秒。\n" +
                           "③ 按【F9】打标记 + 截图。\n" +
                           "④ 保持记录，准备走去 B1。",
                    expect = "基线：玩家在屏幕中央偏下、BOSS 在屏幕中央附近，两人都清晰可见、都不贴边。相机与玩家水平距离约 5.2m。",
                },
            },
        },

        // ---------------------------------------------------------------- B
        new C3Segment
        {
            title = "B：5m 处正对，按 A/D 侧移 3~4 步",
            lockOn = false,
            routeHint = "在 BOSS 正前方做横向侧移：D 向右 → A 向左（穿过正中）→ D 再回右侧。每到一个节点停住 2 秒。",
            nextEntryHint = "C 段入口：C1 就在正中（-20, 0, 0），从 B3 按住【A】往回走 2.5m 即到。",
            nodes = new C3Node[]
            {
                new C3Node
                {
                    id = "B1",
                    position = new Vector3(-18.5f, 0f, 0f),
                    todo = "按住【D】侧移到这里后立刻松手站住。\n① 到点先按【F9】打标记。\n② 然后原地不动 2 秒，观察侧移偏移是否归零。",
                    expect = "侧移过程中相机本体不横移、只转注视点（玩家在屏幕上向右偏）；松手后 aimSideOffset 在约 0.15s 内回到 0，玩家回到屏幕中央。",
                },
                new C3Node
                {
                    id = "B2",
                    position = new Vector3(-21.5f, 0f, 0f),
                    todo = "按住【A】一路向左侧移到 BOSS 正前方另一侧（会横穿中央）。\n到点松手按【F9】，再静止 2 秒。",
                    expect = "反向侧移时偏移方向对称翻转，换向处不应有跳变；停住后偏移同样归零。",
                },
                new C3Node
                {
                    id = "B3",
                    position = new Vector3(-17.5f, 0f, 0f),
                    todo = "按住【D】向右走回右侧 4m 处。\n到点松手按【F9】，静止 2 秒。\n然后准备去 C1（正中）。",
                    expect = "侧移偏移『建立 → 保持 → 回收』的完整轨迹都在这一段里。",
                },
            },
        },

        // ---------------------------------------------------------------- C
        new C3Segment
        {
            title = "C：5m 处横向绕行圆弧 0°→90°（最关键）",
            lockOn = false,
            routeHint = "贴着地面引导线绕 BOSS 走圆弧：D → D+W → W（键位是相机相对的，相机朝向全程不变）。严禁用鼠标转视角。",
            nextEntryHint = "D 段入口：走到 BOSS 正前方 2m 处（-20, 0, 3）。从 C4 沿引导线往回走即可。",
            nodes = new C3Node[]
            {
                new C3Node
                {
                    id = "C1",
                    position = new Vector3(-20f, 0f, 0f),
                    todo = "回到正中（圆弧 0° 起点）。\n① 按【F9】打标记。\n② 然后按住【D】沿地面引导线开始走圆弧。",
                    expect = "transverseDist ≈ 0：两人还在同一条视轴上，BOSS 在屏幕中央。",
                },
                new C3Node
                {
                    id = "C2",
                    position = new Vector3(-22.5f, 0f, 0.67f),
                    todo = "按住【D】沿弧线走到这里（约 30°）。\n到点按【F9】，不要转视角。",
                    expect = "transverseDist 涨到约 2.5m：BOSS 开始离开屏幕中心，它的 |NDC| 变大。",
                },
                new C3Node
                {
                    id = "C3",
                    position = new Vector3(-24.33f, 0f, 2.5f),
                    todo = "继续沿弧线走（约 60°，D 逐渐换成 W）。\n到点按【F9】。",
                    expect = "transverseDist 约 4.3m：BOSS 已明显偏出中心，正在逼近 |NDC| = 0.85 的安全框。",
                },
                new C3Node
                {
                    id = "C4",
                    position = new Vector3(-25f, 0f, 5f),
                    todo = "走到弧线终点（90°，你已在 BOSS 的左侧 5m 处）。\n按【F9】。这是本轮最重要的一个关键帧。",
                    expect = "transverseDist ≈ 5m —— 正是『当前轨道 R=5.2m 时必然有一人出画』的临界点。BOSS 的 NDC 应该已经接近甚至超过 ±0.85。",
                },
            },
        },

        // ---------------------------------------------------------------- D
        new C3Segment
        {
            title = "D：靠近到 2m 贴脸正对",
            lockOn = false,
            routeHint = "从 C4 走回 BOSS 正前方 2m 处站定（注意别贴到 BOSS 身上）。",
            nextEntryHint = "E 段入口：按【S】一直后退到 -20, 0, -5（距 BOSS 10m）。",
            nodes = new C3Node[]
            {
                new C3Node
                {
                    id = "D1",
                    position = new Vector3(-20f, 0f, 3f),
                    todo = "站到 BOSS 正前方 2m 处，面对它站定。\n按【F9】。",
                    expect = "近身可读性：两人都在屏内，但玩家占比很大；观察相机有没有贴到 / 穿过 BOSS，BOSS 有没有把玩家挡住。",
                },
            },
        },

        // ---------------------------------------------------------------- E
        new C3Segment
        {
            title = "E：退到 10m 处正对",
            lockOn = false,
            routeHint = "按【S】后退到距 BOSS 10m 的位置。",
            nextEntryHint = "F 段入口：从 E1 沿引导线走到 -25, 0, 5（即 C4 的位置）。到点后会自动切换成『锁定状态』。",
            nodes = new C3Node[]
            {
                new C3Node
                {
                    id = "E1",
                    position = new Vector3(-20f, 0f, -5f),
                    todo = "退到 10m 处面对 BOSS 站定。\n按【F9】。",
                    expect = "远距离：两人都变小、屏幕分离度下降。记录这个距离下是否还需要拉远 / 拉近。",
                },
            },
        },

        // ---------------------------------------------------------------- F
        new C3Segment
        {
            title = "F：锁定状态重复 C 段圆弧（90°→0°，反向）",
            lockOn = true,
            routeHint = "走到 F1 后本段会自动锁定 BOSS。沿引导线反向走圆弧：S → S+A → A。",
            nextEntryHint = "全部路线到此结束。",
            nodes = new C3Node[]
            {
                new C3Node
                {
                    id = "F1",
                    position = new Vector3(-25f, 0f, 5f),
                    todo = "到达后本段已自动锁定 BOSS（屏幕会出现锁定图标）。\n" +
                           "① 确认左上仍在 ● REC，按【F9】。\n" +
                           "② 然后按住【S】沿弧线反向走。",
                    expect = "锁定取景下的横向间距响应。与 C 段是同一段几何——对比同一位置的 NDC，就能看出锁定取景把谁拉回了屏幕中心、代价是什么。",
                },
                new C3Node
                {
                    id = "F2",
                    position = new Vector3(-24.33f, 0f, 2.5f),
                    todo = "按住【S】+【A】沿弧线走（约 60°）。\n按【F9】。",
                    expect = "继续观察两人 NDC 与 screenSeparation 的变化。",
                },
                new C3Node
                {
                    id = "F3",
                    position = new Vector3(-22.5f, 0f, 0.67f),
                    todo = "按住【A】为主沿弧线走（约 30°）。\n按【F9】。",
                    expect = "锁定取景下的中段表现。",
                },
                new C3Node
                {
                    id = "F4",
                    position = new Vector3(-20f, 0f, 0f),
                    todo = "走回 0° 终点。\n① 按【F9】打最后一个标记。\n② 按【F8】停止记录。\n③ 按【F7】退出测试模式。",
                    expect = "锁定取景下 transverseDist 从 5m 回落到 0 的对称过程。",
                },
            },
        },
    };

    // ==================================================================================
    //  ⑦ 输出
    // ==================================================================================

    [Header("⑦ 输出")]
    [Tooltip("节点到达日志目录（相对项目根）。与 CameraDiagnosticProbe 的默认目录保持一致")]
    [SerializeField] private string outputDir = "Temp/CameraProbe";

    // ==================================================================================
    //  运行时状态
    // ==================================================================================

    private bool applied;                 // 当前是否处于"已开启"状态（幂等用）
    private Transform player;
    private CharacterController playerCC;
    private Transform boss;
    private CharacterController bossCC;
    private Animator bossAnimator;
    private TargetingSystem targeting;
    private PlayerCameraReset cameraReset;
    private CameraFollowProxy followProxy;
    private PlayerCameraAimTarget aimTarget;
    private CameraDiagnosticProbe probe;
    private CameraShakeController shake;
    private HitstopManager hitstop;
    private Cinemachine.CinemachineFreeLook freeLook;
    private Camera mainCam;

    // ---- 备份（备份 → 应用 → 还原 三件套）----
    private bool hasBackup;
    private Vector3 playerOrigPos; private Quaternion playerOrigRot;
    private Vector3 bossOrigPos;   private Quaternion bossOrigRot;
    private bool playerOrigCCEnabled = true;
    private bool bossOrigCCEnabled = true;
    private Rigidbody bossRigidbody;
    private bool bossOrigIsKinematic;
    private float bossOrigAnimatorSpeed = 1f;
    private bool bossOrigApplyRootMotion = true;
    private bool origSuppressFraming;
    private bool origHasTarget;
    private bool origHasAutoLocked;
    private float origFreeLookX;
    private float origFreeLookY;
    private float origFreeLookMaxSpeedX;
    private float origFreeLookMaxSpeedY;

    private readonly List<Behaviour> supBehaviours = new List<Behaviour>();
    private readonly List<bool> supBehaviourStates = new List<bool>();
    private readonly List<GameObject> supObjects = new List<GameObject>();
    private readonly List<bool> supObjectStates = new List<bool>();

    // ---- 走位进度 ----
    private int curSeg;
    private int curNode;
    private bool nodeArmed;
    private bool allArrived;
    private string lastArrivedId = "";
    private string lastArrivedTodo = "";
    private string lastArrivedExpect = "";
    private string bannerText = "";
    private float bannerUntil;
    private string nodeLogPath = "";
    private float applyTime;

    // ---- 自动保存（免按 F9）----
    private C3Node pendingSaveNode;        // 已到达、正在等待站定的节点
    private C3Segment pendingSaveSeg;
    private float pendingSaveStart;        // 到达时刻（unscaledTime）
    private float settleAccum;             // 连续静止累计时长
    private string saveHint = "";          // HUD 上的保存状态
    private float saveHintUntil;
    private Vector3 lastSaveProbePos;
    private bool lockApplyPending;         // 已切到下一段、但锁定要等上一段的 saved 帧落盘后再应用

    // ---- 分段可见性（只在切段时重算，避免每帧 SetActive）----
    private int lastVisibleSeg = -2;
    private bool lastVisibleAll;

    // ---- 视觉 ----
    private class NodeVisual
    {
        public int seg;
        public int idx;
        public C3Node node;
        public GameObject beam;
        public LineRenderer ring;
    }
    /// <summary>一段路线的可见单元：段内引线 + 方向箭头（同段一起显示 / 隐藏）。</summary>
    private class SegVisual
    {
        public int seg;
        public LineRenderer route;
        public readonly List<LineRenderer> arrows = new List<LineRenderer>();
    }

    private readonly List<NodeVisual> nodeVisuals = new List<NodeVisual>();
    private readonly List<SegVisual> segVisuals = new List<SegVisual>();
    private readonly List<GameObject> createdObjects = new List<GameObject>();
    private readonly List<Material> createdMaterials = new List<Material>();
    private Material matCurrent, matFuture, matPassed, matLine, matLineDim;

    // ==================================================================================
    //  生命周期
    // ==================================================================================

    private void Awake()
    {
        // 3C 测试台是纯开发工具：打包后的实机整体失效（F7 热键、瞬移、屏幕提示全部不生效）。
        if (!Application.isEditor)
        {
            enabled = false;
            return;
        }
    }

    private void Update()
    {
        var kb = Keyboard.current;
        if (kb != null && kb[toggleKey].wasPressedThisFrame)
            testModeOn = !testModeOn;

        if (testModeOn != applied)
        {
            if (testModeOn) ApplyTestMode();
            else RestoreTestMode();
        }

        if (!applied) return;

        UpdateRoute();
        UpdateVisualState();
        if (autoSaveOnArrive) TickPendingSave();
    }

    private void OnDisable()
    {
        if (applied) RestoreTestMode();
    }

    private void OnApplicationQuit()
    {
        if (applied) RestoreTestMode();
    }

    // ==================================================================================
    //  开启
    // ==================================================================================

    private void ApplyTestMode()
    {
        if (applied) return;   // 幂等：重复调用不叠加副作用

        ResolveRefs();
        if (player == null)
        {
            Debug.LogError("[3C] 找不到 Player（Tag=Player）——测试模式未开启。");
            testModeOn = false;
            return;
        }

        BackupOnce();
        var log = new List<string>();

        // ---------- 1) 压制 BOSS ----------
        if (suppressBossAI && boss != null)
        {
            SuppressBehaviour(boss.GetComponent<BossAIController>(), "BossAIController", log);
            SuppressBehaviour(boss.GetComponent<BossDefenseController>(), "BossDefenseController", log);
            SuppressBehaviour(boss.GetComponent<NoticePlayer>(), "NoticePlayer", log);
            SuppressBehaviour(boss.GetComponent<IfSlashBackAfterAttack>(), "IfSlashBackAfterAttack", log);
            SuppressBehaviour(boss.GetComponent<GreatSwordComboEvents>(), "GreatSwordComboEvents", log);
        }

        // ---------- 2) 冻结 BOSS 动画 ----------
        if (freezeBossAnimation && bossAnimator != null)
        {
            bossAnimator.applyRootMotion = false;
            if (freezeBossInIdle && !string.IsNullOrEmpty(bossIdleStateName))
            {
                int h = Animator.StringToHash(bossIdleStateName);
                if (bossAnimator.HasState(0, h)) bossAnimator.Play(h, 0, 0f);
                else Debug.LogWarning("[3C] BOSS 没有 State「" + bossIdleStateName + "」，保持当前姿态冻结。");
            }
            bossAnimator.Update(0f);
            bossAnimator.speed = 0f;
            log.Add("BossAnimator.speed -> 0（applyRootMotion -> false）");
        }

        // ---------- 3) 相机侧 ----------
        if (suppressCameraShake && shake != null)
            SuppressBehaviour(shake, "CameraShakeController", log);

        if (suppressHitstop && hitstop != null)
        {
            hitstop.CancelAndRestore();     // 关键：若不先取消，禁用后卡肉永远结束不了、Animator.speed 永久为 0
            SuppressBehaviour(hitstop, "HitstopManager", log);
        }

        if (cameraReset != null)
        {
            origSuppressFraming = cameraReset.SuppressFraming;
            cameraReset.SuppressFraming = suppressLockFraming;
            log.Add("PlayerCameraReset.SuppressFraming -> " + suppressLockFraming);
        }

        // ---------- 4) 战斗特效 ----------
        if (suppressCombatVFX && player != null)
        {
            SuppressBehaviour(player.GetComponent<PlayerHitVFX>(), "PlayerHitVFX", log);
            // SwordSlashController 在 namespace Script.Player 下，其余两个在全局命名空间——这里全限定避免歧义
            SuppressBehaviour(player.GetComponent<Script.Player.SwordSlashController>(), "SwordSlashController", log);
            SuppressBehaviour(player.GetComponent<PlayerParryVFX>(), "PlayerParryVFX", log);
        }

        // ---------- 5) BOSS UI ----------
        if (suppressBossUI)
        {
            // 用"含非激活"的查找：UI 可能在战斗开始前处于隐藏状态，GameObject.Find 找不到它
            SuppressObject(FindSceneObjectIncludingInactive("BossUIPanel"), "BossUIPanel", log);
            SuppressObject(FindSceneObjectIncludingInactive("BossHealthBarManager"), "BossHealthBarManager", log);
        }

        // ---------- 6) 瞬移到位姿 ----------
        Teleport(player, playerCC, playerStartPosition, playerStartYaw);
        if (boss != null) Teleport(boss, bossCC, bossTestPosition, bossTestYaw);

        // 6.2) 压住 BOSS 的 CharacterController：玩家走过去时是 CC 对 CC 的碰撞把 BOSS 顶走，
        //      上一个节点记下的 BOSS 坐标到下一个节点就不再成立（实测漂了 0.13m）。
        if (suppressBossController && bossCC != null)
        {
            bossCC.enabled = false;
            if (bossRigidbody != null) bossRigidbody.isKinematic = true;   // 万一根上有 Rigidbody，别让它掉下去
            log.Add("Boss CharacterController -> disabled（原 enabled=" + bossOrigCCEnabled +
                    (bossRigidbody != null ? "，Rigidbody -> kinematic" : "") + "）");
        }

        // 6.5) 环绕角归零：camYaw 基线必须是 0°。
        //      本 FreeLook 的 m_BindingMode = WorldSpace，所以 camYaw ≈ m_XAxis.Value；
        //      进入测试前玩家若转过视角，这个值会残留（实测 9.4°），把 transverse 整体压掉。
        //      只动 X（水平环绕），绝不动 Y（0.8 是俯仰，动了镜头会朝天）。
        if (resetOrbitYawOnEntry && freeLook != null)
        {
            freeLook.m_XAxis.Value = 0f;
            log.Add("FreeLook.m_XAxis -> 0（camYaw 基线归零）");
        }

        // 6.6) 掐断鼠标 Look：本 FreeLook 的 X/Y 轴由 CinemachineInputProvider 驱动（见 PlayerCameraReset 注释），
        //      只归零一次挡不住后续输入——实测第二轮入场 0.28s 后 camYaw 就被推到 −2.7° 并保持整轮。
        if (freezeLookInput && freeLook != null)
        {
            freeLook.m_XAxis.m_MaxSpeed = 0f;
            freeLook.m_YAxis.m_MaxSpeed = 0f;
            log.Add("FreeLook X/Y 轴 MaxSpeed -> 0（掐断鼠标转视角；原 " +
                    origFreeLookMaxSpeedX + " / " + origFreeLookMaxSpeedY + "）");
        }

        // 6.7) 俯仰基线固定：不固定的话每一轮的相机高度/俯仰都不同，跨轮不可比
        if (resetOrbitPitchOnEntry && freeLook != null)
        {
            freeLook.m_YAxis.Value = Mathf.Clamp01(orbitPitchOnEntry);
            log.Add("FreeLook.m_YAxis -> " + freeLook.m_YAxis.Value + "（俯仰基线固定，跨轮可比）");
        }

        // 同步相机（否则下一帧才会追上，可能记录到一个瞬态）
        if (followProxy != null) followProxy.SnapToPlayer();
        if (aimTarget == null) aimTarget = FindFirstObjectByType<PlayerCameraAimTarget>();
        if (aimTarget != null) aimTarget.SnapToPlayer();

        // ---------- 7) 编排复位 ----------
        applied = true;
        applyTime = Time.unscaledTime;
        curSeg = 0; curNode = 0; nodeArmed = true; allArrived = false; lockApplyPending = false;
        lastArrivedId = ""; lastArrivedTodo = ""; lastArrivedExpect = "";
        bannerText = "";

        if (segments == null || segments.Length == 0)
        {
            Debug.LogError("[3C] segments 为空——没有路线可走。");
        }

        if (showMarkers || showGuideLines) BuildVisuals();
        ApplySegmentVisibility(true);

        OpenNodeLog();
        ApplyLockForSegment(CurrentSegment());

        // 把 BOSS 交给 probe 当「参考目标」：自由段（A~E）没锁定也要有 transverseDist / ndcTargetX
        if (probe != null) probe.SetReferenceTarget(boss, "Boss(ref)");

        // 自动开始记录（免按 F8）
        if (autoControlProbeRecording && probe != null && !probe.IsRecording)
            probe.StartRecording();

        string saveHow = autoSaveOnArrive ? "抵达站定后自动保存（免按 F9）" : "抵达后按 F9 保存";
        ShowBanner("3C 测试模式已开启 —— " + saveHow + "；按屏幕底部提示走完六段路线", 6f);

        Debug.Log("[3C] 测试模式开启：玩家 " + playerStartPosition + " / BOSS " + bossTestPosition +
                  "；节点日志 " + nodeLogPath);
        if (log.Count > 0) Debug.Log("[3C] 本次压制清单：\n  · " + string.Join("\n  · ", log.ToArray()));
        else Debug.Log("[3C] 本次没有压制任何脚本。");
    }

    /// <summary>备份一次（幂等）。必须在任何修改之前调用。</summary>
    private void BackupOnce()
    {
        if (hasBackup) return;
        hasBackup = true;

        if (player != null)
        {
            playerOrigPos = player.position;
            playerOrigRot = player.rotation;
            playerOrigCCEnabled = playerCC == null || playerCC.enabled;
        }
        if (boss != null)
        {
            bossOrigPos = boss.position;
            bossOrigRot = boss.rotation;
            bossOrigCCEnabled = bossCC == null || bossCC.enabled;
        }
        if (bossAnimator != null)
        {
            bossOrigAnimatorSpeed = bossAnimator.speed;
            bossOrigApplyRootMotion = bossAnimator.applyRootMotion;
        }
        if (targeting != null)
        {
            origHasTarget = targeting.HasTarget;
            origHasAutoLocked = targeting.HasAutoLockedForTest;
        }
        if (freeLook != null)
        {
            origFreeLookX = freeLook.m_XAxis.Value;
            origFreeLookY = freeLook.m_YAxis.Value;
            origFreeLookMaxSpeedX = freeLook.m_XAxis.m_MaxSpeed;
            origFreeLookMaxSpeedY = freeLook.m_YAxis.m_MaxSpeed;
        }
        if (bossRigidbody != null) bossOrigIsKinematic = bossRigidbody.isKinematic;
    }

    // ==================================================================================
    //  关闭 / 还原
    // ==================================================================================

    private void RestoreTestMode()
    {
        if (!applied && !hasBackup)
        {
            testModeOn = false;
            return;
        }

        // 0) 退出前先把还没落盘的关键帧补存——避免"刚站定就按 F7"丢掉最后一个节点。
        //    节点表 saved 行与 probe 的 MARK 行是同步写入的，一定保得住；截图是尽力而为
        //    （同一帧稍后会 Destroy 掉标记物，图里可能没有光柱，属正常）。
        if (autoSaveOnArrive && pendingSaveNode != null) CommitPendingSave(true);

        // 0.5) 退出后不再需要参考目标，免得影响测试模式之外的手动记录
        if (probe != null) probe.SetReferenceTarget(null);

        // 0.6) 立刻停止记录——必须在下面「还原位姿」之前。
        //      否则 CSV 末尾会录到玩家/BOSS 被瞬移回原位那一帧（上一轮 t=51.3 的 playerSpeed 542.8 m/s 就是这么来的），
        //      尾部就成了不可用的尖峰。此刻关键帧补存已完成，MARK 行不会丢。
        if (autoControlProbeRecording && probe != null && probe.IsRecording)
            probe.StopRecording();

        // 1) 清掉运行时创建的标记 / 引导线（只删我们自己建的东西）
        for (int i = 0; i < createdObjects.Count; i++)
            if (createdObjects[i] != null) Destroy(createdObjects[i]);
        createdObjects.Clear();
        segVisuals.Clear();
        nodeVisuals.Clear();
        pendingSaveNode = null;
        pendingSaveSeg = null;
        lockApplyPending = false;
        settleAccum = 0f;
        saveHint = "";
        for (int i = 0; i < createdMaterials.Count; i++)
            if (createdMaterials[i] != null) Destroy(createdMaterials[i]);
        createdMaterials.Clear();
        matCurrent = matFuture = matPassed = matLine = matLineDim = null;

        // 2) 还原取景抑制
        if (cameraReset != null) cameraReset.SuppressFraming = origSuppressFraming;

        // 3) 还原组件 enabled（逆序，与压制顺序对称）
        for (int i = supBehaviours.Count - 1; i >= 0; i--)
        {
            if (supBehaviours[i] != null) supBehaviours[i].enabled = supBehaviourStates[i];
        }
        supBehaviours.Clear();
        supBehaviourStates.Clear();

        // 4) 还原 BOSS 动画
        if (bossAnimator != null)
        {
            bossAnimator.speed = bossOrigAnimatorSpeed;
            bossAnimator.applyRootMotion = bossOrigApplyRootMotion;
        }

        // 5) 还原 UI
        for (int i = supObjects.Count - 1; i >= 0; i--)
        {
            if (supObjects[i] != null) supObjects[i].SetActive(supObjectStates[i]);
        }
        supObjects.Clear();
        supObjectStates.Clear();

        // 6) 还原时间缩放（HitstopManager 会改；保险起见归 1）
        Time.timeScale = 1f;

        // 7) 还原位姿（BOSS 因此回到距玩家 50m 的原位）
        if (restoreOriginalTransforms)
        {
            if (player != null) Teleport(player, playerCC, playerOrigPos, playerOrigRot.eulerAngles.y);
            if (boss != null) Teleport(boss, bossCC, bossOrigPos, bossOrigRot.eulerAngles.y);
            if (followProxy != null) followProxy.SnapToPlayer();
            if (aimTarget != null) aimTarget.SnapToPlayer();
        }
        if (playerCC != null) playerCC.enabled = playerOrigCCEnabled;
        if (bossCC != null) bossCC.enabled = bossOrigCCEnabled;

        // 8) 还原锁定状态与相机环绕角度
        if (targeting != null) targeting.SetLockForTest(origHasTarget, origHasAutoLocked);
        if (bossRigidbody != null) bossRigidbody.isKinematic = bossOrigIsKinematic;
        if (freeLook != null)
        {
            // 轴输入速度必须还原——不还原的话退出测试模式后就再也转不动视角了
            freeLook.m_XAxis.m_MaxSpeed = origFreeLookMaxSpeedX;
            freeLook.m_YAxis.m_MaxSpeed = origFreeLookMaxSpeedY;
            if (restoreCameraOrbit)
            {
                freeLook.m_XAxis.Value = origFreeLookX;
                freeLook.m_YAxis.Value = origFreeLookY;
            }
        }

        // 9) 收尾
        string closedLogPath = nodeLogPath;
        CloseNodeLog();
        hasBackup = false;
        applied = false;
        testModeOn = false;
        Debug.Log("[3C] 测试模式已关闭，全部压制项与位姿已还原（节点日志 " +
                  (string.IsNullOrEmpty(closedLogPath) ? "无" : closedLogPath) + "）。");
    }

    // ==================================================================================
    //  引用 / 压制工具
    // ==================================================================================

    private void ResolveRefs()
    {
        if (player == null)
        {
            var go = GameObject.FindGameObjectWithTag("Player");
            if (go != null)
            {
                player = go.transform;
                playerCC = go.GetComponent<CharacterController>();
            }
        }
        if (boss == null)
        {
            var ai = FindFirstObjectByType<BossAIController>(FindObjectsInactive.Include);
            if (ai != null)
            {
                boss = ai.transform;
                bossCC = ai.GetComponent<CharacterController>();
                bossAnimator = ai.GetComponent<Animator>();
                bossRigidbody = ai.GetComponent<Rigidbody>();
            }
        }
        if (targeting == null && player != null) targeting = player.GetComponent<TargetingSystem>();
        if (cameraReset == null) cameraReset = FindFirstObjectByType<PlayerCameraReset>(FindObjectsInactive.Include);
        if (followProxy == null) followProxy = FindFirstObjectByType<CameraFollowProxy>(FindObjectsInactive.Include);
        if (aimTarget == null) aimTarget = FindFirstObjectByType<PlayerCameraAimTarget>(FindObjectsInactive.Include);
        if (probe == null) probe = FindFirstObjectByType<CameraDiagnosticProbe>(FindObjectsInactive.Include);
        if (shake == null) shake = FindFirstObjectByType<CameraShakeController>(FindObjectsInactive.Include);
        if (hitstop == null) hitstop = FindFirstObjectByType<HitstopManager>(FindObjectsInactive.Include);
        if (freeLook == null) freeLook = FindFirstObjectByType<Cinemachine.CinemachineFreeLook>(FindObjectsInactive.Include);
        if (mainCam == null) mainCam = Camera.main;
    }

    private void SuppressBehaviour(Behaviour b, string label, List<string> log)
    {
        if (b == null) return;
        if (supBehaviours.Contains(b)) return;   // 幂等：不重复备份成"已压制状态"
        supBehaviours.Add(b);
        supBehaviourStates.Add(b.enabled);
        log.Add(label + "（原 enabled=" + b.enabled + "）");
        b.enabled = false;
    }

    private void SuppressObject(GameObject go, string label, List<string> log)
    {
        if (go == null) return;
        if (supObjects.Contains(go)) return;
        for (int i = 0; i < supObjects.Count; i++)
            if (supObjects[i] != null && go.transform.IsChildOf(supObjects[i].transform)) return; // 父级已压制
        supObjects.Add(go);
        supObjectStates.Add(go.activeSelf);
        log.Add(label + " GameObject（原 activeSelf=" + go.activeSelf + "）");
        go.SetActive(false);
    }

    /// <summary>
    /// 按名字找场景物体，**包含已失活的**（GameObject.Find 只找激活物体）。
    /// 过滤掉 Resources.FindObjectsOfTypeAll 会一并返回的 prefab 资源与项目资产。
    /// </summary>
    private static GameObject FindSceneObjectIncludingInactive(string name)
    {
        var all = Resources.FindObjectsOfTypeAll<GameObject>();
        for (int i = 0; i < all.Length; i++)
        {
            var g = all[i];
            if (g != null && g.name == name && g.scene.IsValid()) return g;
        }
        return null;
    }

    /// <summary>瞬移一个带 CharacterController 的角色：必须先关 CC 再改 Transform，否则会被 CC 收回。</summary>
    private static void Teleport(Transform t, CharacterController cc, Vector3 pos, float yaw)
    {
        if (t == null) return;
        bool ccWas = cc != null && cc.enabled;
        if (cc != null) cc.enabled = false;
        t.position = pos;
        t.rotation = Quaternion.Euler(0f, yaw, 0f);
        if (cc != null) cc.enabled = ccWas;
    }

    // ==================================================================================
    //  走位编排
    // ==================================================================================

    private C3Segment CurrentSegment()
    {
        if (segments == null || segments.Length == 0) return null;
        if (curSeg < 0 || curSeg >= segments.Length) return null;
        return segments[curSeg];
    }

    private void UpdateRoute()
    {
        if (allArrived || player == null) return;
        var seg = CurrentSegment();
        if (seg == null || seg.nodes == null || seg.nodes.Length == 0)
        {
            AdvanceSegment();
            return;
        }
        if (curNode < 0 || curNode >= seg.nodes.Length) { AdvanceSegment(); return; }

        var n = seg.nodes[curNode];
        float d = FlatDistance(player.position, n.position);

        if (!nodeArmed)
        {
            // 必须先从上一个节点走出来，避免"下一个节点就在脚下"被瞬间吞掉
            if (d > n.arriveRadius) nodeArmed = true;
            return;
        }
        if (d <= n.arriveRadius) OnNodeReached(seg, n, d);
    }

    private void OnNodeReached(C3Segment seg, C3Node n, float d)
    {
        lastArrivedId = n.id;
        lastArrivedTodo = n.todo;
        lastArrivedExpect = n.expect;
        WriteNodeLog(seg, n, d, "arrive");
        Debug.Log("[3C] 到达节点 " + n.id + "（段 " + seg.title + "），距离 " + d.ToString("F2") + "m");

        // 抵达即排队自动保存：等角色站定后再落盘（截图 + MARK + 节点表 saved 行）
        if (autoSaveOnArrive) BeginPendingSave(seg, n);

        curNode++;
        if (curNode >= seg.nodes.Length)
        {
            // 本段完成
            string msg = "✔ 段 " + seg.title + " 完成！";
            if (!string.IsNullOrEmpty(seg.nextEntryHint)) msg += "\n" + seg.nextEntryHint;
            ShowBanner(msg, 8f);
            AdvanceSegment();
        }
        else
        {
            string tail = autoSaveOnArrive ? "站定即自动保存，然后走向 " : "按提示做完后走向 ";
            ShowBanner("✔ 到达 " + n.id + " —— " + tail + seg.nodes[curNode].id, 4f);
        }

        // 新节点的 arming：若玩家已经站在它半径内，就等玩家先离开
        if (!allArrived)
        {
            var s2 = CurrentSegment();
            if (s2 != null && s2.nodes != null && curNode < s2.nodes.Length)
                nodeArmed = FlatDistance(player.position, s2.nodes[curNode].position) > s2.nodes[curNode].arriveRadius;
        }
    }

    private void AdvanceSegment()
    {
        curSeg++;
        curNode = 0;
        if (segments == null || curSeg >= segments.Length)
        {
            allArrived = true;
            string dir = string.IsNullOrEmpty(outputDir) ? "Temp/CameraProbe" : outputDir;
            ShowBanner("✅ 全部六段走完，测试完成！\n数据在 " + dir + "/ —— probe_*.csv（逐帧轨迹）/ shot_*.png（F9 关键帧）/ test3c_nodes_*.csv（节点对表）。\n按【F7】退出测试模式。", 30f);
            Debug.Log("[3C] 全部节点完成。数据目录：" + dir);
            return;
        }
        RequestLockForCurrentSegment();
        ShowBanner("▶ 进入 " + segments[curSeg].title, 4f);
    }

    /// <summary>
    /// 切段时请求应用本段的锁定状态。
    /// 若上一段最后一个节点的 saved 帧还在等待落盘，就把它挂起——否则那一帧会带上【下一段】的锁定：
    /// 实测 E1 被 F 段污染（locked=1、targetName 从 Boss(ref) 变成真实敌人），
    /// 而且锁定带来的取景旋转会在这 0.3~3s 的等待期里把相机拧走，camYaw / transverse 一起脏。
    /// </summary>
    private void RequestLockForCurrentSegment()
    {
        if (pendingSaveNode != null) { lockApplyPending = true; return; }
        ApplyLockForSegment(CurrentSegment());
    }

    private void ApplyLockForSegment(C3Segment seg)
    {
        if (seg == null || targeting == null) return;
        // 自由段：强制解锁并挡住自动索敌（否则贴近的 BOSS 会被自动锁上）
        // 锁定段：强制锁定，供 F 段采集锁定取景数据
        targeting.SetLockForTest(seg.lockOn, true);
    }

    private static float FlatDistance(Vector3 a, Vector3 b)
    {
        float dx = a.x - b.x, dz = a.z - b.z;
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    // ==================================================================================
    //  自动保存（免按 F9）
    // ==================================================================================

    private void BeginPendingSave(C3Segment seg, C3Node n)
    {
        // 上一个还没存完就又到点了（例如直接跑穿）：先把上一个立刻落盘，保证一节点一帧、顺序不乱
        if (pendingSaveNode != null) CommitPendingSave(true);
        pendingSaveNode = n;
        pendingSaveSeg = seg;
        pendingSaveStart = Time.unscaledTime;
        settleAccum = 0f;
    }

    private void TickPendingSave()
    {
        if (player != null) lastSaveProbePos = player.position;
        if (pendingSaveNode == null) return;

        float speed = CurrentPlayerSpeed();
        if (speed <= autoSaveSettleSpeed) settleAccum += Time.unscaledDeltaTime;
        else settleAccum = 0f;

        bool settled = settleAccum >= Mathf.Max(autoSaveSettleTime, 0.01f);
        bool timedOut = Time.unscaledTime - pendingSaveStart >= Mathf.Max(autoSaveTimeout, 0.1f);
        bool tooEarly = Time.unscaledTime - applyTime < Mathf.Max(autoSaveMinDelay, 0f);
        if (!tooEarly && (settled || timedOut)) CommitPendingSave(!settled);
    }

    /// <summary>落盘一个关键帧。forced=true 表示没等到站定就超时强制保存（此时 speed 不为 0，分析时要剔除）。</summary>
    private void CommitPendingSave(bool forced)
    {
        var n = pendingSaveNode;
        var seg = pendingSaveSeg;
        pendingSaveNode = null;
        pendingSaveSeg = null;
        settleAccum = 0f;
        if (n == null) return;

        WriteNodeLog(seg, n, FlatDistance(player.position, n.position), "saved", forced);

        bool shot = probe != null && probe.CaptureSnapshot(n.id);

        string how = forced ? "（未站定，超时保存）" : "";
        if (!shot) how += "（未截图：找不到探针）";
        else if (probe != null && !probe.IsRecording) how += "（未记 MARK：当前未在记录，按 F8）";

        saveHint = "💾 已自动保存 " + n.id + how;
        saveHintUntil = Time.unscaledTime + 4f;
        ShowBanner(saveHint, 3f);
        Debug.Log("[3C] " + saveHint);

        // 关键帧（CSV 行 + 截图）已经在【本段自己的锁定状态】下落盘，现在才允许切到下一段的锁定
        if (lockApplyPending)
        {
            lockApplyPending = false;
            ApplyLockForSegment(CurrentSegment());
        }
    }

    /// <summary>当前玩家水平速度（米/秒）。优先用 CameraFollowProxy 的口径（与侧移偏移同源）。</summary>
    private float CurrentPlayerSpeed()
    {
        if (followProxy != null) return followProxy.PlayerPlanarSpeed;
        if (player == null) return 0f;
        Vector3 d = player.position - lastSaveProbePos;
        d.y = 0f;
        return d.magnitude / Mathf.Max(Time.unscaledDeltaTime, 1e-5f);
    }

    // ==================================================================================
    //  视觉：标记 + 引导线
    // ==================================================================================

    private void BuildVisuals()
    {
        matCurrent = MakeMaterial(new Color(1f, 0.95f, 0.2f));
        matFuture = MakeMaterial(new Color(0.15f, 0.85f, 1f));
        matPassed = MakeMaterial(new Color(0.2f, 0.55f, 0.25f));
        matLine = MakeMaterial(new Color(1f, 0.85f, 0.25f));
        matLineDim = MakeMaterial(new Color(0.25f, 0.6f, 0.75f));

        var root = new GameObject("C3TestMode_Visuals");
        createdObjects.Add(root);

        // 节点标记
        if (showMarkers && segments != null)
        {
            for (int s = 0; s < segments.Length; s++)
            {
                var seg = segments[s];
                if (seg == null || seg.nodes == null) continue;
                for (int i = 0; i < seg.nodes.Length; i++)
                {
                    var n = seg.nodes[i];
                    if (n == null) continue;
                    var v = new NodeVisual { seg = s, idx = i, node = n };

                    // 竖直光柱（圆柱体，去掉碰撞体——绝不能挡住玩家或 CinemachineCollider）
                    var beam = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                    beam.name = "C3_Beam_" + n.id;
                    var col = beam.GetComponent<Collider>();
                    if (col != null) Destroy(col);
                    beam.transform.SetParent(root.transform, true);
                    beam.transform.position = n.position + Vector3.up * (beamHeight * 0.5f);
                    beam.transform.localScale = new Vector3(0.09f, beamHeight * 0.5f, 0.09f);
                    var mr = beam.GetComponent<MeshRenderer>();
                    mr.sharedMaterial = matFuture;
                    mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    mr.receiveShadows = false;
                    v.beam = beam;

                    // 地面圆环
                    var ringGo = new GameObject("C3_Ring_" + n.id);
                    ringGo.transform.SetParent(root.transform, true);
                    ringGo.transform.position = n.position + Vector3.up * 0.03f;
                    var lr = ringGo.AddComponent<LineRenderer>();
                    lr.useWorldSpace = false;
                    lr.loop = true;
                    lr.positionCount = 48;
                    lr.startWidth = lr.endWidth = 0.06f;
                    lr.sharedMaterial = matLineDim;
                    lr.startColor = lr.endColor = Color.white;
                    lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    lr.receiveShadows = false;
                    lr.numCornerVertices = 2;
                    for (int k = 0; k < 48; k++)
                    {
                        float a = k / 48f * Mathf.PI * 2f;
                        lr.SetPosition(k, new Vector3(Mathf.Cos(a) * ringRadius, 0f, Mathf.Sin(a) * ringRadius));
                    }
                    v.ring = lr;

                    nodeVisuals.Add(v);
                }
            }
        }

        // 引导线：按段分组——每段一条自己的路线（含从上一段末节点进来的入段引线）+ 方向箭头。
        // 可见性交给 ApplySegmentVisibility，同一时刻只有当前段可见。
        if (showGuideLines && segments != null)
        {
            for (int s = 0; s < segments.Length; s++)
            {
                var seg = segments[s];
                if (seg == null || seg.nodes == null || seg.nodes.Length == 0) continue;

                // 本段要走的点 = 上一段最后一个节点（入段引线）+ 本段全部节点
                var pts = new List<Vector3>();
                if (s > 0 && segments[s - 1] != null && segments[s - 1].nodes != null && segments[s - 1].nodes.Length > 0)
                {
                    var prevNode = segments[s - 1].nodes[segments[s - 1].nodes.Length - 1];
                    if (prevNode != null) pts.Add(prevNode.position);
                }
                for (int i = 0; i < seg.nodes.Length; i++)
                    if (seg.nodes[i] != null) pts.Add(seg.nodes[i].position);

                var sv = new SegVisual { seg = s };

                if (pts.Count >= 2)
                {
                    var go = new GameObject("C3_SegLine_" + s);
                    go.transform.SetParent(root.transform, true);
                    var lr = go.AddComponent<LineRenderer>();
                    lr.useWorldSpace = true;
                    lr.positionCount = pts.Count;
                    lr.startWidth = lr.endWidth = 0.14f;
                    lr.sharedMaterial = matLine;
                    lr.startColor = lr.endColor = Color.white;
                    lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    lr.receiveShadows = false;
                    for (int i = 0; i < pts.Count; i++) lr.SetPosition(i, pts[i] + Vector3.up * 0.06f);
                    sv.route = lr;
                }

                // 每条腿中点画一个方向箭头（V 形）
                for (int i = 0; i + 1 < pts.Count; i++)
                {
                    Vector3 a = pts[i], b = pts[i + 1];
                    Vector3 dir = b - a; dir.y = 0f;
                    if (dir.sqrMagnitude < 0.04f) continue;
                    dir.Normalize();
                    Vector3 right = Vector3.Cross(Vector3.up, dir).normalized;
                    Vector3 mid = Vector3.Lerp(a, b, 0.5f) + Vector3.up * 0.05f;
                    var go = new GameObject("C3_Arrow_" + s + "_" + i);
                    go.transform.SetParent(root.transform, true);
                    var lr = go.AddComponent<LineRenderer>();
                    lr.useWorldSpace = true;
                    lr.positionCount = 3;
                    lr.startWidth = lr.endWidth = 0.1f;
                    lr.sharedMaterial = matLine;
                    lr.startColor = lr.endColor = Color.white;
                    lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    lr.receiveShadows = false;
                    lr.SetPosition(0, mid - dir * 0.4f + right * 0.28f);
                    lr.SetPosition(1, mid + dir * 0.25f);
                    lr.SetPosition(2, mid - dir * 0.4f - right * 0.28f);
                    sv.arrows.Add(lr);
                }

                segVisuals.Add(sv);
            }
        }
    }

    /// <summary>
    /// 分段可见性：showOnlyCurrentSegment 时，同一时刻只显示【当前段】的光柱 / 圆环 / 路线 / 箭头。
    /// 只在切段（或全部完成）时重算一次，不每帧 SetActive。
    /// </summary>
    private void ApplySegmentVisibility(bool force = false)
    {
        int visSeg = allArrived ? -1 : curSeg;
        if (!force && visSeg == lastVisibleSeg && allArrived == lastVisibleAll) return;
        lastVisibleSeg = visSeg;
        lastVisibleAll = allArrived;

        for (int i = 0; i < nodeVisuals.Count; i++)
        {
            var v = nodeVisuals[i];
            if (v == null) continue;
            bool show = !showOnlyCurrentSegment || v.seg == visSeg;
            if (v.beam != null && v.beam.activeSelf != show) v.beam.SetActive(show);
            if (v.ring != null && v.ring.gameObject.activeSelf != show) v.ring.gameObject.SetActive(show);
        }
        for (int i = 0; i < segVisuals.Count; i++)
        {
            var sv = segVisuals[i];
            if (sv == null) continue;
            bool show = !showOnlyCurrentSegment || sv.seg == visSeg;
            if (sv.route != null && sv.route.gameObject.activeSelf != show) sv.route.gameObject.SetActive(show);
            for (int k = 0; k < sv.arrows.Count; k++)
            {
                var a = sv.arrows[k];
                if (a != null && a.gameObject.activeSelf != show) a.gameObject.SetActive(show);
            }
        }
    }

    private Material MakeMaterial(Color c)
    {
        Shader sh = Shader.Find("Universal Render Pipeline/Unlit");
        if (sh == null) sh = Shader.Find("Unlit/Color");
        if (sh == null) sh = Shader.Find("Sprites/Default");
        var m = new Material(sh);
        m.color = c;
        createdMaterials.Add(m);
        return m;
    }

    private void UpdateVisualState()
    {
        if (!showMarkers && !showGuideLines) return;

        ApplySegmentVisibility();

        float t = Time.unscaledTime;
        float pulse = 1f + 0.18f * Mathf.Sin(t * 5f);

        for (int i = 0; i < nodeVisuals.Count; i++)
        {
            var v = nodeVisuals[i];
            if (v == null || v.node == null) continue;
            if (v.beam != null && !v.beam.activeSelf) continue;   // 非当前段：已被分段可见性隐藏
            bool isCurrent = !allArrived && v.seg == curSeg && v.idx == curNode;
            bool isPassed = v.seg < curSeg || (v.seg == curSeg && v.idx < curNode) || allArrived;

            var mat = isCurrent ? matCurrent : (isPassed ? matPassed : matFuture);
            if (v.beam != null)
            {
                var mr = v.beam.GetComponent<MeshRenderer>();
                if (mr != null) mr.sharedMaterial = mat;
                float s = isCurrent ? pulse : 1f;
                v.beam.transform.localScale = new Vector3(0.09f * s, beamHeight * 0.5f, 0.09f * s);
            }
            if (v.ring != null) v.ring.sharedMaterial = isCurrent ? matLine : matLineDim;
        }
    }

    // ==================================================================================
    //  节点日志
    // ==================================================================================

    private void OpenNodeLog()
    {
        try
        {
            if (!Directory.Exists(outputDir)) Directory.CreateDirectory(outputDir);
            nodeLogPath = Path.Combine(outputDir, "test3c_nodes_" + System.DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
            File.WriteAllText(nodeLogPath,
                "wallTime,unscaledTime,segment,node,playerX,playerY,playerZ,playerYaw," +
                "bossX,bossY,bossZ,horizDist,transverse,camDist,aimSideOffset,locked,camYaw,phase,speed,forced\n");
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[3C] 节点日志无法写入：" + e.Message);
            nodeLogPath = "";
        }
    }

    private void CloseNodeLog()
    {
        nodeLogPath = "";
    }

    /// <summary>
    /// 写一行节点记录。phase：arrive=刚跨进到达圈（还在动）；saved=自动保存时的站定位姿（关键帧）。
    /// forced=1：没等到站定、被下一个节点的到达强制补存——这一行的位姿已经是【下一个节点】的位置，
    /// 节点号与位姿必然错配，分析时必须按 forced 列剔除（run1 的 C1/C2/C3 就是这么脏的）。
    /// </summary>
    private void WriteNodeLog(C3Segment seg, C3Node n, float d, string phase, bool forced = false)
    {
        if (string.IsNullOrEmpty(nodeLogPath)) return;
        if (mainCam == null) mainCam = Camera.main;

        Vector3 fwd = mainCam != null ? mainCam.transform.forward : Vector3.forward;
        Vector3 right = mainCam != null ? mainCam.transform.right : Vector3.right;
        fwd.y = 0f; fwd.Normalize();
        right.y = 0f; right.Normalize();

        Vector3 toBoss = boss != null ? boss.position - player.position : Vector3.zero;
        toBoss.y = 0f;
        float transverse = boss != null ? Vector3.Dot(toBoss, right) : 0f;
        float camDist = mainCam != null ? Vector3.Distance(mainCam.transform.position, player.position) : -1f;
        float aimSide = followProxy != null ? followProxy.AimSideOffset : 0f;
        bool locked = targeting != null && targeting.HasTarget;

        string line = string.Join(",",
            System.DateTime.Now.ToString("HH:mm:ss.fff"),
            (Time.unscaledTime - applyTime).ToString("F3"),
            Escape(seg != null ? seg.title : ""),
            n.id,
            player.position.x.ToString("F3"),
            player.position.y.ToString("F3"),
            player.position.z.ToString("F3"),
            player.eulerAngles.y.ToString("F1"),
            boss != null ? boss.position.x.ToString("F3") : "",
            boss != null ? boss.position.y.ToString("F3") : "",
            boss != null ? boss.position.z.ToString("F3") : "",
            (boss != null ? FlatDistance(player.position, boss.position) : -1f).ToString("F3"),
            transverse.ToString("F3"),
            camDist.ToString("F3"),
            aimSide.ToString("F4"),
            locked ? "1" : "0",
            (mainCam != null ? mainCam.transform.eulerAngles.y : 0f).ToString("F1"),
            phase,
            CurrentPlayerSpeed().ToString("F3"),
            forced ? "1" : "0");

        try { File.AppendAllText(nodeLogPath, line + "\n"); }
        catch (System.Exception e) { Debug.LogWarning("[3C] 节点日志写入失败：" + e.Message); }
    }

    private static string Escape(string s)
    {
        return string.IsNullOrEmpty(s) ? "" : s.Replace(",", " ").Replace("\n", " ");
    }

    // ==================================================================================
    //  提示 UI
    // ==================================================================================

    private void ShowBanner(string text, float seconds)
    {
        bannerText = text;
        bannerUntil = Time.unscaledTime + seconds;
    }

    private void OnGUI()
    {
        // ① 打包后的实机绝不绘制任何调试文字。
        if (!Application.isEditor) return;
        if (!Application.isPlaying) return;

        if (!showHud) return;

        // ② 未进入测试模式时不画任何东西 —— 原来左下角常驻的「3C 测试模式：关闭中…按【F7】进入」会出现在游戏画面里。
        if (!applied) return;

        if (showScreenLabels) DrawNodeLabels();
        DrawBanner();
        DrawTaskPanel();
    }

    private void DrawNodeLabels()
    {
        if (mainCam == null) mainCam = Camera.main;
        if (mainCam == null) return;

        for (int i = 0; i < nodeVisuals.Count; i++)
        {
            var v = nodeVisuals[i];
            if (v == null || v.node == null) continue;
            if (showOnlyCurrentSegment && (allArrived || v.seg != curSeg)) continue;   // 只标注当前段
            Vector3 wp = v.node.position + Vector3.up * (beamHeight + 0.5f);
            Vector3 sp = mainCam.WorldToScreenPoint(wp);
            if (sp.z <= 0.1f) continue;
            float x = sp.x, y = Screen.height - sp.y;
            if (x < -80f || x > Screen.width + 80f || y < -40f || y > Screen.height + 40f) continue;

            bool isCurrent = !allArrived && v.seg == curSeg && v.idx == curNode;
            bool isPassed = v.seg < curSeg || (v.seg == curSeg && v.idx < curNode) || allArrived;
            Color c = isCurrent ? new Color(1f, 0.95f, 0.2f) : (isPassed ? new Color(0.45f, 0.85f, 0.45f, 0.85f) : new Color(0.6f, 0.9f, 1f, 0.9f));
            Label(new Rect(x - 60f, y - 18f, 120f, 36f), v.node.id, isCurrent ? 24 : 17, c, isCurrent, TextAnchor.MiddleCenter);
        }
    }

    private void DrawBanner()
    {
        if (bannerText.Length == 0 || Time.unscaledTime > bannerUntil) return;
        float w = Mathf.Min(Screen.width - 80f, 900f);
        float h = 96f;
        Rect r = new Rect((Screen.width - w) * 0.5f, 60f, w, h);
        Fill(r, new Color(0.05f, 0.06f, 0.09f, 0.86f));
        Label(new Rect(r.x + 16f, r.y + 8f, r.width - 32f, r.height - 16f), bannerText, 18,
            new Color(1f, 0.97f, 0.75f), true, TextAnchor.MiddleCenter);
    }

    private void DrawTaskPanel()
    {
        float w = Mathf.Min(Screen.width - 40f, 1180f);
        float h = 232f;   // 多留一行给自动保存状态
        Rect r = new Rect((Screen.width - w) * 0.5f, Screen.height - h - 14f, w, h);
        Fill(r, new Color(0f, 0f, 0f, 0.66f));

        float x = r.x + 16f;
        float y = r.y + 8f;
        float innerW = r.width - 32f;

        // 标题行
        string segTitle = CurrentSegment() != null ? CurrentSegment().title : "（无）";
        string head = "3C 测试模式  ●  " + (allArrived ? "全部完成" : "当前段 " + segTitle) +
                      "   |   " + ProbeStatus() +
                      "   |   " + (autoSaveOnArrive ? "自动保存 ON" : "F9 手动标记") +
                      "   |   F8 记录 / F9 补打 / F7 退出";
        Label(new Rect(x, y, innerW, 24f), head, 15, new Color(0.85f, 0.95f, 1f), true, TextAnchor.MiddleLeft);
        y += 26f;

        if (saveHint.Length > 0 && Time.unscaledTime < saveHintUntil)
        {
            Label(new Rect(x, y, innerW, 22f), saveHint, 15, new Color(0.55f, 1f, 0.7f), true, TextAnchor.MiddleLeft);
            y += 22f;
        }

        if (allArrived)
        {
            string dir = string.IsNullOrEmpty(outputDir) ? "Temp/CameraProbe" : outputDir;
            Label(new Rect(x, y, innerW, 120f),
                "✅ 六段路线全部走完。\n\n数据文件在 " + dir + "/ ：\n" +
                "  · probe_*.csv —— 逐帧轨迹（transverseDist / ndcPlayerX / ndcTargetX / aimSideOffset …）\n" +
                "  · shot_*.png —— 每个关键帧的截图（自动保存时文件名带节点号），与 CSV 里的 MARK 行一一对应\n" +
                "  · test3c_nodes_*.csv —— 节点表；取 phase=saved 的行即为站定后的关键帧位姿\n\n" +
                "按【F7】退出测试模式（玩家与 BOSS 会自动还原）。",
                15, Color.white, false, TextAnchor.UpperLeft);
            return;
        }

        // 刚到达的节点：要做什么 + 预期
        if (lastArrivedId.Length > 0)
        {
            Label(new Rect(x, y, innerW, 22f), "【" + lastArrivedId + "】要做什么", 16, new Color(1f, 0.9f, 0.35f), true, TextAnchor.MiddleLeft);
            y += 22f;
            Label(new Rect(x, y, innerW, 62f), lastArrivedTodo, 15, Color.white, false, TextAnchor.UpperLeft);
            y += 62f;
            Label(new Rect(x, y, innerW, 22f), "预期观察：" + lastArrivedExpect, 14, new Color(0.7f, 0.95f, 0.75f), false, TextAnchor.UpperLeft);
            y += 24f;
        }

        // 下一个节点
        var seg = CurrentSegment();
        if (seg != null && seg.nodes != null && curNode < seg.nodes.Length)
        {
            var n = seg.nodes[curNode];
            float d = player != null ? FlatDistance(player.position, n.position) : -1f;
            Label(new Rect(x, y, innerW, 22f),
                "▶ 下一个节点：" + n.id + "（距你 " + d.ToString("F1") + " m） —— " + seg.routeHint,
                15, new Color(0.7f, 0.9f, 1f), true, TextAnchor.MiddleLeft);
        }
        else if (seg != null)
        {
            Label(new Rect(x, y, innerW, 22f), "▶ " + seg.nextEntryHint, 15, new Color(0.7f, 0.9f, 1f), true, TextAnchor.MiddleLeft);
        }
    }

    private string ProbeStatus()
    {
        if (probe == null) probe = FindFirstObjectByType<CameraDiagnosticProbe>(FindObjectsInactive.Include);
        if (probe == null) return "未找到 CameraDiagnosticProbe";
        return probe.IsRecording ? ("● REC  " + probe.SampleCount + " 条") : "○ 未记录（按 F8 开始）";
    }

    private static void Fill(Rect r, Color c)
    {
        var prev = GUI.color;
        GUI.color = c;
        GUI.DrawTexture(r, Texture2D.whiteTexture);
        GUI.color = prev;
    }

    private static void Label(Rect r, string text, int size, Color color, bool bold, TextAnchor anchor)
    {
        var st = new GUIStyle(GUI.skin.label);
        st.fontSize = size;
        st.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;
        st.alignment = anchor;
        st.wordWrap = true;
        st.normal.textColor = color;
        GUI.Label(r, text, st);
    }
}
