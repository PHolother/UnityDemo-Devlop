using System.Collections;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;

/// <summary>
/// 翻滚修复 · 打包版验收探针。
/// 只有存在 &lt;exe目录&gt;/ProbeLogs/_dodge_probe_on.txt 标记文件时才运行（编辑器里同一规则），
/// 因此正常游戏行为完全不受影响；删掉标记文件即关闭。
/// 检查：① 不变量 isDodging 且 Animator 不在 Roll/RollChain 的连续帧时长；② 实机时序压力下每段锁定时长。
/// </summary>
public class DodgeChainProbe : MonoBehaviour
{
    private static bool booted;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Boot()
    {
        if (booted) return;
        if (!MarkerExists()) return;
        booted = true;
        var go = new GameObject("DodgeChainProbe");
        DontDestroyOnLoad(go);
        go.AddComponent<DodgeChainProbe>();
    }

    private static string RootDir() { return Directory.GetParent(Application.dataPath).FullName; }

    private static bool MarkerExists()
    {
        try { return File.Exists(Path.Combine(RootDir(), "ProbeLogs", "_dodge_probe_on.txt")); }
        catch { return false; }
    }

    private static FieldInfo fPlayerInput, fIsDodging;
    private static MethodInfo mTryDodge, mOnDodgeEnd;

    private PlayerDodge dodge;
    private PlayerMove move;
    private Animator anim;
    private int rollHash, chainHash;

    private readonly StringBuilder sb = new StringBuilder();
    private string outPath;
    private bool monitor;
    private float badStart = -1f;
    private float worstBad;

    private IEnumerator Start()
    {
        string root = RootDir();
        Directory.CreateDirectory(Path.Combine(root, "ProbeLogs"));
        outPath = Path.Combine(root, "ProbeLogs", "dodge_fix_verify_" + System.DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");

        rollHash = Animator.StringToHash("Roll");
        chainHash = Animator.StringToHash("RollChain");

        var t = typeof(PlayerDodge);
        fIsDodging = t.GetField("isDodging", BindingFlags.NonPublic | BindingFlags.Instance);
        mTryDodge = t.GetMethod("TryDodge", BindingFlags.NonPublic | BindingFlags.Instance);
        mOnDodgeEnd = t.GetMethod("OnDodgeEnd", BindingFlags.Public | BindingFlags.Instance);
        fPlayerInput = typeof(PlayerMove).GetField("playerInput", BindingFlags.NonPublic | BindingFlags.Instance);

        Write("# DodgeFixVerify (packaged build)");
        Flush();

        GameFlowDebugOptions.BossNoAI = true;
        GameFlowDebugOptions.PlayerInvincible = true;
        GameFlowDebugOptions.PlayerInfiniteStamina = true;

        yield return new WaitForSecondsRealtime(1.0f);
        var gf = GameFlowController.Instance;
        if (gf != null) gf.StartBattle();
        float t0 = Time.unscaledTime;
        while (Time.timeScale < 0.5f && Time.unscaledTime - t0 < 20f) yield return null;
        yield return new WaitForSecondsRealtime(2.0f);

        dodge = FindObjectOfType<PlayerDodge>(true);
        if (dodge == null) { Write("## no player"); Flush(); yield break; }
        move = dodge.GetComponent<PlayerMove>();
        anim = dodge.GetComponent<Animator>();
        Write("## ready");
        Flush();

        monitor = true;
        int normal = 0, abnormal = 0;
        ResetRoll();
        yield return new WaitForSeconds(1.5f);
        for (int i = 0; i < 24; i++)
        {
            float tA = Time.time;
            Tap();
            if (!IsDodging()) { yield return new WaitForSeconds(0.3f); continue; }
            while (IsDodging() && Time.time - tA < 1.8f) yield return null;
            float lockDur = Time.time - tA;
            if (lockDur > 0.72f && lockDur < 0.88f) normal++;
            else { abnormal++; Write("  cycle#" + i + " lock=" + lockDur.ToString("0.000") + "s"); }
            while (Time.time - tA < 0.86f) yield return null;
            ResetRoll();
            yield return new WaitForSeconds(0.05f);
        }
        monitor = false;
        Write("STRESS normal=" + normal + " abnormal=" + abnormal);
        Write("## INVARIANT worstSustainedBadDodgingNoAnim = " + worstBad.ToString("0.000") + "s");
        Write("## DONE");
        Flush();
        Debug.Log("[DodgeFixVerify] done: " + outPath);
    }

    private void Update()
    {
        if (dodge == null) return;
        if (move != null && fPlayerInput != null) fPlayerInput.SetValue(move, new Vector2(0f, 1f));
        if (!monitor) return;
        bool dg = IsDodging();
        var c = anim.GetCurrentAnimatorStateInfo(0);
        var n = anim.GetNextAnimatorStateInfo(0);
        bool roll = c.shortNameHash == rollHash || c.shortNameHash == chainHash
                 || n.shortNameHash == rollHash || n.shortNameHash == chainHash;
        if (dg && !roll)
        {
            if (badStart < 0f) badStart = Time.time;
            float d = Time.time - badStart;
            if (d > worstBad) worstBad = d;
        }
        else badStart = -1f;
    }

    private bool IsDodging() { return fIsDodging != null && dodge != null && (bool)fIsDodging.GetValue(dodge); }
    private void Tap() { if (mTryDodge != null) mTryDodge.Invoke(dodge, null); }
    private void ResetRoll() { if (mOnDodgeEnd != null) { mOnDodgeEnd.Invoke(dodge, null); mOnDodgeEnd.Invoke(dodge, null); } }

    private void Write(string line) { sb.Append(line).Append('\n'); }

    private void Flush() { try { File.AppendAllText(outPath, sb.ToString()); sb.Length = 0; } catch { } }

    private void OnDestroy()
    {
        Flush();
        if (fPlayerInput != null && move != null) fPlayerInput.SetValue(move, Vector2.zero);
    }
}
