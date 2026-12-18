using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// 鼠标视角死区处理器（Input System Processor）：|delta| 小于阈值的本帧鼠标位移被整体归零。
/// 只滤掉「手部微抖 / 鼠标硬件噪声」造成的视角微小抖动（表现为画面轻微晃、走不直），
/// 不做任何缩放或平滑 —— 灵敏度完全不变，超过阈值的位移原样透传。
///
/// 阈值来源（优先级从高到低）：
///   1. <see cref="OverrideMin"/>（静态覆盖）—— 由场景 Player 物体上的 <see cref="PlayerLookDeadzone"/>
///      组件写入，这是本项目**唯一推荐的手调入口**（Inspector 可见，Play 中拖动即时生效）。
///   2. <see cref="min"/>（本处理器自身默认值 / 绑定参数）—— 没有覆盖时的兜底。
///
/// 注册名：Input System 会自动去掉类名尾部的 "Processor" ⇒ 输入绑定里写 "MouseDeltaDeadzone"。
/// 生效位置：Assets/TestMove/PlayerInput/My project.inputactions → Look 动作 → &lt;Mouse&gt;/delta 绑定。
/// </summary>
public class MouseDeltaDeadzoneProcessor : InputProcessor<Vector2>
{
    /// <summary>处理器默认死区阈值（像素）：没有 PlayerLookDeadzone 覆盖时用这个值。</summary>
    public const float DefaultMin = 2f;

    [Tooltip("|delta| 小于此值（像素）的鼠标位移被归零。仅在没有 PlayerLookDeadzone 覆盖时生效")]
    public float min = DefaultMin;

    /// <summary>
    /// 全局覆盖阈值（像素）：&lt; 0 = 不覆盖，退回 <see cref="min"/>。<br/>
    /// 写入方：<see cref="PlayerLookDeadzone"/>（场景 Player 物体；调节位置见该类 Tooltip）。
    /// </summary>
    public static float OverrideMin = -1f;

    /// <summary>当前真正生效的死区阈值（像素）—— 探针/日志用。</summary>
    public static float EffectiveMin(float fallbackMin) => OverrideMin >= 0f ? OverrideMin : fallbackMin;

    // 阈值允许在 Play 中实时改，所以禁用「值没变就复用上次结果」的缓存
    public override CachingPolicy cachingPolicy => CachingPolicy.EvaluateOnEveryRead;

    public override Vector2 Process(Vector2 value, InputControl control)
    {
        float threshold = EffectiveMin(min);
        if (threshold > 0f && value.magnitude < threshold) return Vector2.zero;
        return value;
    }
}
