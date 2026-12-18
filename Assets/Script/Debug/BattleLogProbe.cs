using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using Script.Base.BattleAttribute;

/// <summary>
/// 战斗时间轴探针 —— 只为「录制素材后按时间点抽取」服务，不参与任何战斗逻辑。
///
/// 设计（2026-10-23 用户需求）：
///   1. 运行时自建（RuntimeInitializeOnLoadMethod），**不改场景、不挂组件**，避免场景 Reload 与漏挂。
///   2. 战斗中只在内存里攒字符串（事件稀疏，一局 &lt; 200 条），**只在「一局结束」时写一次文件**，
///      所以不会因为磁盘 IO 干扰帧率/卡肉。
///   3. 一局的分界：玩家死亡 / BOSS 死亡 / 中途退出（OnApplicationQuit）/ 场景卸载。
///      每局写一段：绝对时间戳 + 相对时间轴 + 事件计数摘要。
///   4. ★ 2026-10-23 用户改版：**每开一次游戏 = 一个 battlelog 文件**，全部放进 `BattleLogs/` 文件夹：
///        · 文件夹位置 = 原来 BattleLog.txt 所在目录 ⇒ `<exe同级>/BattleLogs`（打包）或 `<工程根>/BattleLogs`（编辑器）；
///        · 文件名 = **开始游戏的时间戳**（`yyyy-MM-dd_HH-mm-ss.txt`，同一秒重复启动会加 `_2`）；
///        · 文件**首行 = 战斗开始的时间戳**，之后的内容与改版前完全一样（SESSION 头 + 每局 ROUND 段）。
///      同一局游戏里打多轮（开始战斗 → 死了再打一次）都写进同一个文件、按顺序追加。
///
/// 事件来源：
///   · 现有脚本里插入的一行 <see cref="BattleLog.Mark"/>（零副作用：探针不存在时直接 return）
///   · 运行时订阅的 UnityEvent（Poise.OnImbalance / Health.OnHealthChanged）
///   · 每帧轮询两个廉价状态（卡肉 IsFrozen、战意 100/200 穿越）
///
/// 关闭方式：把整个文件删掉即可（插入的调用点会自动 no-op，因为 BattleLog.Probe 恒为 null）。
/// </summary>
public static class BattleLog
{
    /// <summary>运行时实例；未初始化时为 null，所有 Mark 自动 no-op。</summary>
    public static BattleLogProbe Probe;

    public static void Mark(string tag, string detail = null)
    {
        var p = Probe;
        if (p == null) return;
        p.Add(tag, detail);
    }

    /// <summary>开一局（战斗开始 / BOSS 发现玩家）。已在局内会先收口上一局。</summary>
    public static void RoundStart(string detail = null)
    {
        var p = Probe;
        if (p == null) return;
        p.OpenRound(detail);
    }

    /// <summary>收一局（玩家死亡 / BOSS 死亡 / 中途退出）。</summary>
    public static void RoundEnd(string reason)
    {
        var p = Probe;
        if (p == null) return;
        p.CloseRound(reason);
    }
}

public class BattleLogProbe : MonoBehaviour
{
    // ── 配置 ────────────────────────────────────────────────────────────────
    /// <summary>打包版首选目录：exe 同级下的 BattleLogs（旧版这里存的是 BattleLog.txt）。</summary>
    private const string PreferredDir = @"F:\WYnightDemo\BattleLogs";
    private const float RescanInterval = 1.0f;   // 引用缺失时的重扫节流（秒）
    private const bool VerboseConsole = false;   // true = 同时打 Console（排查探针本身用，录制时保持 false）

    // 游戏启动时间：BeforeSceneLoad 抓一次 —— 同时是「本次游戏」文件名的来源
    private static DateTime gameOpenWall;
    private static float gameOpenRealtime;

    // ── 运行时 ──────────────────────────────────────────────────────────────
    private readonly List<string> events = new List<string>(256);
    private readonly Dictionary<string, int> counters = new Dictionary<string, int>(16);
    private readonly HashSet<string> bossSkillIds = new HashSet<string>(StringComparer.Ordinal);
    private string playerRootName = "Player";
    private int playerHpEvents;
    private bool implicitRoundStart;

    private bool roundOpen;
    private int roundIndex;
    private float roundStartTime;      // Time.time（不随场景重载重置）
    private float roundStartRealtime;  // realtimeSinceStartup（卡肉/暂停也不受影响）
    private DateTime roundStartWall;
    private string roundStartDetail = "";

    // 本次游戏第一场战斗的开始时间（写进文件首行）
    private bool firstBattleStartSet;
    private DateTime firstBattleStartWall;

    private string outDir;
    private string outPath;
    private bool headerWritten;

    // 轮询状态
    private bool prevFrozen;
    private float prevWill = -1f;
    private float lastRescanTime = -999f;

    // 订阅缓存
    private readonly List<Poise> poiseRefs = new List<Poise>(4);
    private readonly List<Health> healthRefs = new List<Health>(4);
    private readonly List<UnityAction<int>> healthHandlers = new List<UnityAction<int>>(4);

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void CaptureGameOpen()
    {
        if (gameOpenWall != default) return;
        gameOpenWall = DateTime.Now;
        gameOpenRealtime = Time.realtimeSinceStartup;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (BattleLog.Probe != null) return;
        var go = new GameObject("[BattleLogProbe]");
        DontDestroyOnLoad(go);
        BattleLog.Probe = go.AddComponent<BattleLogProbe>();
    }

    // ── 生命周期 ────────────────────────────────────────────────────────────

    private void Awake()
    {
        if (gameOpenWall == default)
        {
            gameOpenWall = DateTime.Now;
            gameOpenRealtime = Time.realtimeSinceStartup;
        }
        outDir = ResolveOutputDirectory();
        EnsureDirectory(outDir);
        outPath = BuildUniquePath(outDir, gameOpenWall);
        Debug.Log("[BattleLog] 本次游戏的战斗日志：" + outPath);
        SceneManager.sceneLoaded += OnSceneLoaded;
        SceneManager.sceneUnloaded += OnSceneUnloaded;
        Rescan();
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneUnloaded -= OnSceneUnloaded;
    }

    private void OnSceneLoaded(Scene s, LoadSceneMode mode)
    {
        // 场景重载（开局 / 再打一次）：旧引用全失效，重扫；本局状态保留（由一局结束逻辑负责收口）
        ClearSubscriptions();
        prevWill = -1f;
        Rescan();
    }

    private void OnSceneUnloaded(Scene s)
    {
        // 中途退出战斗（回菜单 / 切场景）也算一局结束
        CloseRound("SCENE_UNLOAD");
    }

    private void OnApplicationQuit()
    {
        CloseRound("APP_QUIT");
        // 一次都没开打也要留一个 battlelog（用户口径：每开一次游戏就有一个 battlelog）
        if (!headerWritten)
        {
            EnsureHeader();
            AppendToFileRaw("（本次游戏未进入战斗：玩家没有触发 BOSS 发现判定）\n\n");
        }
    }

    // ── 对外：记一条事件 ────────────────────────────────────────────────────

    public void Add(string tag, string detail)
    {
        if (!roundOpen) OpenRound("IMPLICIT(" + tag + ")");   // 漏了战斗开始也要能记录，不丢事件

        float t = Time.time - roundStartTime;
        string line = string.Format(CultureInfo.InvariantCulture,
            "  {0,8:0.00}  | {1,-20} | {2}",
            t, tag, detail ?? "");

        if (events.Count < 4000) events.Add(line);

        counters.TryGetValue(tag, out int c);
        counters[tag] = c + 1;

        if (tag == "BOSS_SKILL" && !string.IsNullOrEmpty(detail))
        {
            int sp = detail.IndexOf(' ');
            bossSkillIds.Add(sp > 0 ? detail.Substring(0, sp) : detail);
        }

        if (VerboseConsole) Debug.Log("[BattleLog] " + line);
    }

    public void OpenRound(string detail)
    {
        if (roundOpen) CloseRound("RESTART");
        roundOpen = true;
        roundIndex++;
        roundStartTime = Time.time;
        roundStartRealtime = Time.realtimeSinceStartup;
        roundStartWall = DateTime.Now;
        roundStartDetail = detail ?? "";
        events.Clear();
        counters.Clear();
        bossSkillIds.Clear();
        playerHpEvents = 0;
        implicitRoundStart = !string.IsNullOrEmpty(detail) && detail.StartsWith("IMPLICIT", StringComparison.Ordinal);

        // 文件首行要的「战斗开始时间戳」= 本次游戏第一场战斗的开打时刻
        if (!firstBattleStartSet)
        {
            firstBattleStartSet = true;
            firstBattleStartWall = roundStartWall;
        }

        Add("ROUND_START", detail + "  wall=" + roundStartWall.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));

        // 开打即落盘文件头（一次几百字节，不干扰帧率）：这样「战斗开始」那一刻 BattleLogs 里就有这一局的文件，
        // 中途崩溃/强杀也不会丢整份日志。首行 = 战斗开始的时间戳。
        EnsureHeader();
    }

    public void CloseRound(string reason)
    {
        if (!roundOpen) return;

        float dur = Time.time - roundStartTime;
        Add("ROUND_END", reason + "  duration=" + dur.ToString("0.00", CultureInfo.InvariantCulture) + "s");

        var sb = new StringBuilder(4096);
        sb.AppendLine("================================================================");
        sb.AppendFormat("ROUND {0:00}   GAME_OPEN  {1:yyyy-MM-dd HH:mm:ss.fff}\n",
            roundIndex, gameOpenWall);
        sb.AppendFormat("           BATTLE_START {0:yyyy-MM-dd HH:mm:ss.fff}  afterOpen={1:0.00}s  utcOffset={2:0.0}h\n",
            roundStartWall, (roundStartWall - gameOpenWall).TotalSeconds,
            TimeZoneInfo.Local.GetUtcOffset(roundStartWall).TotalHours);
        sb.AppendFormat("  why={0}   duration={1:0.00}s   unity={2}   scene={3}   mode={4}\n",
            roundStartDetail, dur, Application.unityVersion,
            SceneManager.GetActiveScene().name, (Application.isEditor ? "EDITOR" : "BUILD"));
        sb.AppendLine("  ------------------------------------------------------------------");
        foreach (var e in events) sb.Append(e).Append('\n');
        sb.AppendLine("  ------------------------------------------------------------------");
        sb.Append("  SUMMARY  ");
        foreach (var kv in counters) sb.Append(kv.Key).Append('=').Append(kv.Value).Append("  ");
        sb.AppendLine();
        AppendScore(sb, dur);
        sb.AppendLine("================================================================");
        sb.AppendLine();

        AppendToFile(sb.ToString());

        roundOpen = false;
        events.Clear();
        counters.Clear();
    }

    // ── 每帧：两件廉价轮询 ──────────────────────────────────────────────────

    private void Update()
    {
        if (!roundOpen) return;

        // ① 卡肉：IsFrozen 上升沿/下降沿 = 一次命中的卡肉开始/结束（证明打击感在同一帧发生了）
        var hs = HitstopManager.Instance;
        if (hs != null)
        {
            bool frozen = hs.IsFrozen;
            if (frozen != prevFrozen)
            {
                prevFrozen = frozen;
                Add(frozen ? "HITSTOP_ON" : "HITSTOP_OFF", "");
            }
        }

        // ② 战意穿越 100 / 200（凌然线 / 大招线）
        if (Time.frameCount % 6 == 0)   // 每 6 帧查一次足够（战意只在命中时跳变）
        {
            var will = FindPlayerWill();
            if (will != null)
            {
                float w = will.GetCurrentWill();
                if (prevWill >= 0f)
                {
                    if (prevWill < 100f && w >= 100f) Add("WILL_100", "凌然开始");
                    if (prevWill >= 100f && w < 100f) Add("WILL_DROP", "掉出凌然");
                    if (prevWill < 200f && w >= 200f) Add("WILL_200", "大招可用");
                }
                prevWill = w;
            }
        }

        // 引用补齐（场景切换/对象重建后）
        if ((poiseRefs.Count == 0 || healthRefs.Count == 0) &&
            Time.unscaledTime - lastRescanTime > RescanInterval)
        {
            Rescan();
        }
    }

    private BattleWill FindPlayerWill()
    {
        var all = FindObjectsOfType<BattleWill>();
        return all.Length > 0 ? all[0] : null;
    }

    private void ClearSubscriptions()
    {
        foreach (var p in poiseRefs)
        {
            if (p == null) continue;
            p.OnImbalance.RemoveListener(OnImbalance);
            p.OnImbalanceEnd.RemoveListener(OnImbalanceEnd);
        }
        poiseRefs.Clear();

        for (int i = 0; i < healthRefs.Count; i++)
        {
            var h = healthRefs[i];
            if (h == null || i >= healthHandlers.Count) continue;
            h.OnHealthChanged.RemoveListener(healthHandlers[i]);
        }
        healthRefs.Clear();
        healthHandlers.Clear();
    }

    /// <summary>重扫 Health / Poise 并订阅（幂等：先退订再订）。</summary>
    private void Rescan()
    {
        lastRescanTime = Time.unscaledTime;
        ClearSubscriptions();

        var playerGo = GameObject.FindGameObjectWithTag("Player");
        if (playerGo != null) playerRootName = playerGo.transform.root.name;

        foreach (var p in FindObjectsOfType<Poise>())
        {
            if (p == null) continue;
            p.OnImbalance.AddListener(OnImbalance);
            p.OnImbalanceEnd.AddListener(OnImbalanceEnd);
            poiseRefs.Add(p);
        }

        foreach (var h in FindObjectsOfType<Health>())
        {
            if (h == null) continue;
            var captured = h;
            UnityAction<int> handler = delta => OnHealthChangedFrom(captured, delta);
            captured.OnHealthChanged.AddListener(handler);
            healthRefs.Add(captured);
            healthHandlers.Add(handler);
        }
    }

    private void OnImbalance() { Add("POISE_BREAK", "失衡触发"); }
    private void OnImbalanceEnd() { Add("POISE_END", "失衡结束"); }

    private void OnHealthChangedFrom(Health source, int delta)
    {
        if (delta == 0) return;   // UI 刷新信号（Invoke(0)），不是真伤害
        string who = source != null ? source.transform.root.name : "unknown";
        if (source != null && who == playerRootName) playerHpEvents++;
        Add("HP", who + " delta=" + delta);
    }

    // ── 文件 ────────────────────────────────────────────────────────────────

    private int Count(string tag)
    {
        return counters.TryGetValue(tag, out int c) ? c : 0;
    }

    /// <summary>
    /// 自动按「单局打分卡（每项 1 分）」计算，不再需要人工逐项数。
    /// 判据与 Memory/report/战斗时间轴探针与素材筛选-2026.10.23.md 一致。
    /// </summary>
    private void AppendScore(StringBuilder sb, float dur)
    {
        int breaks = Count("POISE_BREAK");
        int exec = Count("EXECUTE_START");
        int ult = Count("ULT_START");
        int reflect = Count("BLADE_REFLECT");
        int parry = Count("GUARD_Parry");
        int broken = Count("GUARD_Broken");
        int fail = Count("GUARD_Fail");
        int skillKinds = bossSkillIds.Count;

        bool c1 = !implicitRoundStart && roundStartDetail.StartsWith("boss_notice", StringComparison.Ordinal);
        bool c2 = dur >= 120f && dur <= 240f;
        bool c3 = breaks >= 1 && breaks <= 2;
        bool c4 = exec >= 1;
        bool c5 = ult >= 1;
        bool c6 = reflect >= 4;
        bool c7 = parry >= 3;
        bool c8 = broken <= 1 && fail <= 4;
        bool c9 = playerHpEvents >= 2 && playerHpEvents <= 4;
        bool c10 = skillKinds >= 5;

        int score = 0;
        if (c1) score++;
        if (c2) score++;
        if (c3) score++;
        if (c4) score++;
        if (c5) score++;
        if (c6) score++;
        if (c7) score++;
        if (c8) score++;
        if (c9) score++;
        if (c10) score++;

        string grade = score >= 10 ? "MAIN / 主片满分"
                     : score >= 8 ? "USABLE / 可用素材"
                     : score >= 6 ? "CLIP / 只取片段"
                     : "REJECT / 不建议";

        sb.AppendLine("  ------------------------------------------------------------------");
        sb.AppendFormat("  SCORE  {0}/10  ({1})\n", score, grade);
        sb.AppendFormat("    1 正常开打         {0,-4}  why={1}\n", c1 ? "PASS" : "FAIL", roundStartDetail);
        sb.AppendFormat("    2 时长 120-240s    {0,-4}  {1:0.00}s\n", c2 ? "PASS" : "FAIL", dur);
        sb.AppendFormat("    3 失衡 1-2 次      {0,-4}  {1} 次\n", c3 ? "PASS" : "FAIL", breaks);
        sb.AppendFormat("    4 处决 >=1         {0,-4}  {1} 次\n", c4 ? "PASS" : "FAIL", exec);
        sb.AppendFormat("    5 大招 >=1         {0,-4}  {1} 次\n", c5 ? "PASS" : "FAIL", ult);
        sb.AppendFormat("    6 刀气反弹 >=4     {0,-4}  {1} 次\n", c6 ? "PASS" : "FAIL", reflect);
        sb.AppendFormat("    7 招架 >=3         {0,-4}  {1} 次\n", c7 ? "PASS" : "FAIL", parry);
        sb.AppendFormat("    8 破防<=1/未防<=4  {0,-4}  破防={1} 未防={2}\n", c8 ? "PASS" : "FAIL", broken, fail);
        sb.AppendFormat("    9 玩家受击 2-4 次  {0,-4}  {1} 次\n", c9 ? "PASS" : "FAIL", playerHpEvents);
        sb.AppendFormat("   10 招式种类 >=5     {0,-4}  {1} 种\n", c10 ? "PASS" : "FAIL", skillKinds);
    }

    /// <summary>
    /// 输出目录：打包版 = exe 同级的 BattleLogs（旧 BattleLog.txt 的位置）；编辑器 = 工程根/BattleLogs；
    /// 都拿不到时退回 persistentDataPath/BattleLogs。
    /// </summary>
    private static string ResolveOutputDirectory()
    {
        try
        {
            string preferredParent = Path.GetDirectoryName(PreferredDir);
            if (!string.IsNullOrEmpty(preferredParent) && Directory.Exists(preferredParent))
                return PreferredDir;
        }
        catch { /* 忽略，走兜底 */ }

        try
        {
            string root = Path.GetDirectoryName(Application.dataPath);
            if (!string.IsNullOrEmpty(root)) return Path.Combine(root, "BattleLogs");
        }
        catch { /* 忽略 */ }

        return Path.Combine(Application.persistentDataPath, "BattleLogs");
    }

    private static void EnsureDirectory(string dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        try
        {
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[BattleLog] 建目录失败：" + e.Message + " → " + dir);
        }
    }

    /// <summary>文件名 = 开始游戏的时间戳（同一秒重复启动时加 _2/_3…，不覆盖旧日志）。</summary>
    private static string BuildUniquePath(string dir, DateTime wall)
    {
        string baseName = wall.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        string candidate = Path.Combine(dir, baseName + ".txt");
        for (int i = 2; File.Exists(candidate) && i < 1000; i++)
            candidate = Path.Combine(dir, baseName + "_" + i + ".txt");
        return candidate;
    }

    /// <summary>
    /// 文件头（只在第一次写盘时落一次）：**首行 = 战斗开始的时间戳**，之后与旧版一致。
    /// </summary>
    private void EnsureHeader()
    {
        if (headerWritten) return;
        headerWritten = true;

        var sb = new StringBuilder(512);
        if (firstBattleStartSet)
        {
            sb.AppendFormat("战斗开始 {0:yyyy-MM-dd HH:mm:ss.fff}    （游戏启动 {1:yyyy-MM-dd HH:mm:ss.fff}，启动后 {2:0.00}s 开打）\n",
                firstBattleStartWall, gameOpenWall, (firstBattleStartWall - gameOpenWall).TotalSeconds);
        }
        else
        {
            sb.AppendFormat("战斗开始 {0:yyyy-MM-dd HH:mm:ss.fff}    （本次游戏未进入战斗，时间＝游戏启动时间）\n",
                gameOpenWall);
        }
        sb.AppendFormat("##### GAME_OPEN {0:yyyy-MM-dd HH:mm:ss.fff}  realtime={1:0.000}s  unity={2}  mode={3}  path={4}\n",
            gameOpenWall, gameOpenRealtime, Application.unityVersion,
            (Application.isEditor ? "EDITOR" : "BUILD"), outPath);
        sb.AppendFormat("##### SESSION OPEN {0:yyyy-MM-dd HH:mm:ss.fff}\n", DateTime.Now);

        AppendToFileRaw(sb.ToString());
    }

    private void AppendToFile(string text)
    {
        EnsureHeader();
        AppendToFileRaw(text);
    }

    private void AppendToFileRaw(string text)
    {
        try
        {
            if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir)) Directory.CreateDirectory(outDir);
            File.AppendAllText(outPath, text, new UTF8Encoding(false));
        }
        catch (Exception e)
        {
            Debug.LogWarning("[BattleLog] 写文件失败：" + e.Message + " → " + outPath);
        }
    }
}
