using UnityEngine;

/// <summary>
/// 鼠标视角死区设置（挂在场景 Player 物体上）。
/// 作用：把「鼠标每帧位移模长 |delta| 小于阈值就归零」的死区阈值写进
/// <see cref="MouseDeltaDeadzoneProcessor"/>，滤掉手部微抖/硬件噪声导致的视角微小抖动。
///
/// ★ 这是本项目鼠标死区的**唯一手调入口**：
///   调节位置①（推荐）：Unity 场景 Player 物体 → 本组件 Inspector 的「Look Deadzone Pixels」，
///                      Play 中直接拖动即可实时生效（每帧检测变化并重新写入）。
///   调节位置②（整表配置）：Config/PlayerConfig.xlsx → PlayerBase 表 → lookDeadzonePixels，
///                      改完点 Window/Refresh Config XLSX，或下次进 Play 自动读取。
/// 取值口径：0 = 关闭死区（原样透传，用于对照）；1 = 只滤硬件噪声；
///           2~3 = 手感明显更稳（默认 2）；> 4 会把刻意的慢速瞄准也吃掉。
/// 说明：死区按「每帧位移」判定，所以它同时会抹掉极慢的匀速转视角——
///       想要「慢速也跟手」就调小，想要「静止时画面绝对不晃」就调大。
/// </summary>
[DisallowMultipleComponent]
public class PlayerLookDeadzone : MonoBehaviour
{
    /// <summary>配表键名（PlayerConfig.xlsx → PlayerBase 表；PlayerConfigApplier 按同名反射写入）。</summary>
    public const string ConfigKey = "lookDeadzonePixels";

    [Header("鼠标视角死区")]
    [Tooltip("鼠标视角死区（像素）：鼠标本帧位移长度 |delta| 小于此值时被归零，" +
             "用于滤掉手部微抖/硬件噪声引起的视角微小抖动（读数：本帧 delta 模长）。\n" +
             "0 = 关闭（原样透传）；1 = 只滤硬件噪声；2~3 = 手感明显更稳（默认 2）；>4 = 连刻意的慢速瞄准也会被吃掉。\n" +
             "★ 调节位置：就是本字段（Player 物体 → PlayerLookDeadzone 组件），Play 中拖动即时生效；" +
             "整表配置在 Config/PlayerConfig.xlsx → PlayerBase 表 → lookDeadzonePixels。")]
    [SerializeField] private float lookDeadzonePixels = 2f;

    [Tooltip("写入时输出一条日志（换阈值时打印一次）")]
    [SerializeField] private bool logOnApply = true;

    // 上一次真正写进处理器的值（用于 Play 中检测 Inspector 改动）
    private float appliedValue = -1f;

    /// <summary>当前配置的死区阈值（像素）。</summary>
    public float LookDeadzonePixels => lookDeadzonePixels;

    /// <summary>当前真正生效的阈值（像素）：覆盖优先，否则用处理器默认值。</summary>
    public static float EffectiveDeadzonePixel =>
        MouseDeltaDeadzoneProcessor.EffectiveMin(MouseDeltaDeadzoneProcessor.DefaultMin);

    private void OnEnable()
    {
        Apply();
    }

    private void OnDisable()
    {
        // 退出 Play / 组件被禁用：撤销覆盖，避免把编辑器状态带到下一次运行
        MouseDeltaDeadzoneProcessor.OverrideMin = -1f;
        appliedValue = -1f;
    }

    private void Update()
    {
        // Play 中在 Inspector 拖数值：下一帧就生效（不必重进 Play）
        if (!Mathf.Approximately(appliedValue, lookDeadzonePixels)) Apply();
    }

    /// <summary>把当前阈值写进鼠标死区处理器（配表刷新与 Inspector 改动都走这里）。</summary>
    public void Apply()
    {
        float v = Mathf.Max(0f, lookDeadzonePixels);
        MouseDeltaDeadzoneProcessor.OverrideMin = v;
        appliedValue = lookDeadzonePixels;
        if (logOnApply)
        {
            Debug.Log($"[PlayerLookDeadzone] 鼠标视角死区 = {v:0.##} 像素（0=关闭；调节位置：Player 物体本组件 / " +
                      $"Config/PlayerConfig.xlsx → PlayerBase 表 → {ConfigKey}）");
        }
    }
}
