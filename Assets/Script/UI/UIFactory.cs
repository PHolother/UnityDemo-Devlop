using System;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

/// <summary>
/// 运行时 UI 工厂（首尾界面专用：开始菜单 / 胜利结算 / 死亡结算）。
///
/// 为什么全部运行时代码创建：
/// 本工程多次踩过「场景里手摆的 RectTransform 值丢失 / VerticalLayoutGroup 覆盖动态 UI」的坑
/// （见 Memory/report 里血条、战意环、技能图标的记录），既有 HUD 一律运行时代码创建。
/// 首尾界面沿用同一口径：不依赖场景序列化 ⇒ 换机 / 打包 / 重载场景行为一致，也不会因为
/// 场景 YAML 手工编辑出错。
///
/// 字体口径：
/// - 英文（ENEMY FELLED / YOU DIED）用内置字体（LegacyRuntime/Arial），粗体稳定；
/// - 中文文案用系统字体（Microsoft YaHei / SimHei / SimSun …），本机与 Windows 打包环境都有；
///   找不到系统中文字体时自动回退英文（见 <see cref="L"/>），绝不出现方块字。
/// </summary>
public static class UIFactory
{
    // ============================ 字体 ============================

    private static bool fontsResolved;
    private static Font cjkFont;
    private static Font latinFont;

    /// <summary>本机是否有可用的中文字体（决定 UI 文案用中文还是英文）。</summary>
    public static bool HasCjk
    {
        get { ResolveFonts(); return cjkFont != null; }
    }

    /// <summary>中文字体（可能为 null）。</summary>
    public static Font Cjk
    {
        get { ResolveFonts(); return cjkFont; }
    }

    /// <summary>中文优先、无中文字体时用英文的文案选择器。用法：UIFactory.L("开始战斗", "START GAME")。</summary>
    public static string L(string zh, string en)
    {
        return HasCjk ? zh : en;
    }

    /// <summary>内置拉丁字体（LegacyRuntime 优先，老版本回退 Arial）——与 PlayerUIManager 同一口径。</summary>
    public static Font Latin
    {
        get
        {
            if (latinFont != null) return latinFont;
            try { latinFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); } catch (Exception) { }
            if (latinFont == null)
            {
                try { latinFont = Resources.GetBuiltinResource<Font>("Arial.ttf"); } catch (Exception) { }
            }
            return latinFont;
        }
    }

    /// <summary>UI 文案字体：中文可用则用系统中文字体，否则退回内置拉丁字体（此时文案已自动换英文）。</summary>
    public static Font UiFont
    {
        get { return HasCjk ? cjkFont : Latin; }
    }

    // 常见 Windows / macOS / Linux 中文字体家族名，按优先级排列
    private static readonly string[] CjkFontCandidates =
    {
        "Microsoft YaHei UI", "Microsoft YaHei", "MSYH", "SimHei", "黑体",
        "SimSun", "宋体", "DengXian", "等线", "Noto Sans SC", "Noto Sans CJK SC",
        "Source Han Sans SC", "PingFang SC", "Hiragino Sans GB", "Arial Unicode MS",
    };

    private static void ResolveFonts()
    {
        if (fontsResolved) return;
        fontsResolved = true;
        try { cjkFont = TryCreateCjkFont(); } catch (Exception) { cjkFont = null; }
        if (cjkFont != null)
        {
            Debug.Log("[UIFactory] 中文 UI 字体 = " + cjkFont.name);
        }
        else
        {
            Debug.Log("[UIFactory] 未找到系统中文字体：UI 文案自动回退英文（不会出现方块字）");
        }
    }

    private static Font TryCreateCjkFont()
    {
        string[] installed = null;
        try { installed = Font.GetOSInstalledFontNames(); } catch (Exception) { }

        if (installed != null && installed.Length > 0)
        {
            foreach (string want in CjkFontCandidates)
            {
                string match = null;
                for (int i = 0; i < installed.Length; i++)
                {
                    string have = installed[i];
                    if (string.IsNullOrEmpty(have)) continue;
                    if (string.Equals(have, want, StringComparison.OrdinalIgnoreCase)
                        || have.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        match = have;
                        break;
                    }
                }
                Font f = CreateOsFont(match);
                if (f != null) return f;
            }
            return null;
        }

        // 拿不到字体清单的平台：盲试常见家族名（失败就回退英文）
        foreach (string want in CjkFontCandidates)
        {
            Font f = CreateOsFont(want);
            if (f != null) return f;
        }
        return null;
    }

    private static Font CreateOsFont(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        try { return Font.CreateDynamicFontFromOSFont(name, 48); }
        catch (Exception) { return null; }
    }

    // ============================ 基础组件 ============================

    /// <summary>建一个带 RectTransform 的 UI 子物体（不设置锚点，由调用方决定）。</summary>
    public static RectTransform CreateRect(string name, Transform parent)
    {
        var go = new GameObject(name, typeof(RectTransform));
        var rt = go.GetComponent<RectTransform>();
        rt.SetParent(parent, false);
        rt.localScale = Vector3.one;
        return rt;
    }

    /// <summary>把 RectTransform 拉满父物体（可留边距）。</summary>
    public static RectTransform Stretch(RectTransform rt, float left = 0f, float bottom = 0f, float right = 0f, float top = 0f)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.offsetMin = new Vector2(left, bottom);
        rt.offsetMax = new Vector2(-right, -top);
        return rt;
    }

    /// <summary>居中锚点 + 指定位置/尺寸。</summary>
    public static RectTransform Center(RectTransform rt, Vector2 anchoredPos, Vector2 sizeDelta)
    {
        rt.anchorMin = new Vector2(0.5f, 0.5f);
        rt.anchorMax = new Vector2(0.5f, 0.5f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = anchoredPos;
        rt.sizeDelta = sizeDelta;
        return rt;
    }

    /// <summary>纯色 Image（无 sprite ⇒ 实心矩形）。</summary>
    public static Image CreateImage(Transform parent, string name, Color color, bool raycastTarget = false)
    {
        var rt = CreateRect(name, parent);
        var img = rt.gameObject.AddComponent<Image>();
        img.color = color;
        img.raycastTarget = raycastTarget;
        return img;
    }

    /// <summary>文本（默认自动换行、不挡点击）。</summary>
    public static Text CreateText(
        Transform parent,
        string name,
        string content,
        int fontSize,
        Color color,
        TextAnchor anchor,
        Font font = null,
        bool bold = false,
        bool overflowHorizontal = false)
    {
        var rt = CreateRect(name, parent);
        var text = rt.gameObject.AddComponent<Text>();
        text.font = font != null ? font : UiFont;
        text.fontSize = fontSize;
        text.text = content;
        text.color = color;
        text.alignment = anchor;
        text.raycastTarget = false;
        text.supportRichText = true;
        text.lineSpacing = 1.1f;
        text.horizontalOverflow = overflowHorizontal ? HorizontalWrapMode.Overflow : HorizontalWrapMode.Wrap;
        text.verticalOverflow = VerticalWrapMode.Overflow;
        if (bold) text.fontStyle = FontStyle.Bold;
        return text;
    }

    /// <summary>给文本加单层描边（金色字的白边就是它）。</summary>
    public static Outline AddOutline(Graphic target, Color color, float distance)
    {
        if (target == null) return null;
        var outline = target.gameObject.AddComponent<Outline>();
        outline.effectColor = color;
        outline.effectDistance = new Vector2(distance, -distance);
        outline.useGraphicAlpha = true;
        return outline;
    }

    /// <summary>
    /// 调试选项的一行勾选控件：深色底条 + 左侧方框（外框/内面/勾）+ 文案，整行可点。
    /// </summary>
    public static UIDebugToggle CreateDebugToggle(
        Transform parent,
        string name,
        string label,
        Vector2 anchoredPos,
        Vector2 size,
        bool initial,
        Action<bool> onChanged)
    {
        var row = Center(CreateRect(name, parent), anchoredPos, size);

        var bg = row.gameObject.AddComponent<Image>();
        bg.color = new Color(0f, 0f, 0f, 0.55f);
        bg.raycastTarget = true;

        float boxX = -size.x * 0.5f + 46f;

        var frame = CreateImage(row, "BoxFrame", new Color(0.72f, 0.69f, 0.62f, 0.55f));
        Center(frame.rectTransform, new Vector2(boxX, 0f), new Vector2(34f, 34f));

        var face = CreateImage(row, "BoxFace", new Color(0.07f, 0.07f, 0.08f, 1f));
        Center(face.rectTransform, new Vector2(boxX, 0f), new Vector2(30f, 30f));

        var mark = CreateImage(row, "Check", new Color(1f, 0.82f, 0.45f, 1f));
        Center(mark.rectTransform, new Vector2(boxX, 0f), new Vector2(18f, 18f));

        var labelText = CreateText(row, "Label", label, 28,
            new Color(0.82f, 0.80f, 0.74f, 1f), TextAnchor.MiddleLeft, UiFont, false);
        var lrt = labelText.rectTransform;
        lrt.anchorMin = new Vector2(0f, 0f);
        lrt.anchorMax = new Vector2(1f, 1f);
        lrt.pivot = new Vector2(0.5f, 0.5f);
        lrt.offsetMin = new Vector2(80f, 0f);
        lrt.offsetMax = new Vector2(-16f, 0f);

        var toggle = row.gameObject.AddComponent<UIDebugToggle>();
        toggle.Bind(bg, face, mark, initial, onChanged);
        return toggle;
    }

    /// <summary>
    /// 文字按钮：深色底条 + 文字 + 下边细线；悬停/选中时整体提亮成金色。
    /// 不用 Button.ColorTint（它是乘算，深色底上提亮几乎没有效果），改用 UIButtonFeedback 直接插值。
    /// </summary>
    public static Button CreateButton(
        Transform parent,
        string name,
        string label,
        Vector2 anchoredPos,
        Vector2 size,
        int fontSize = 30)
    {
        var rt = Center(CreateRect(name, parent), anchoredPos, size);

        var bg = rt.gameObject.AddComponent<Image>();
        bg.color = new Color(0f, 0f, 0f, 0.55f);
        bg.raycastTarget = true;

        var button = rt.gameObject.AddComponent<Button>();
        button.targetGraphic = bg;
        button.transition = Selectable.Transition.None;   // 提亮由 UIButtonFeedback 负责

        var labelText = CreateText(
            rt, "Label", label, fontSize,
            new Color(0.82f, 0.80f, 0.74f, 1f),
            TextAnchor.MiddleCenter, UiFont, false);
        Stretch(labelText.rectTransform, 12f, 0f, 12f, 0f);

        // 下边细线：静止时很淡，悬停时金色
        var line = CreateImage(rt, "Underline", new Color(1f, 1f, 1f, 0.10f));
        line.rectTransform.anchorMin = new Vector2(0f, 0f);
        line.rectTransform.anchorMax = new Vector2(1f, 0f);
        line.rectTransform.pivot = new Vector2(0.5f, 0f);
        line.rectTransform.offsetMin = new Vector2(8f, 0f);
        line.rectTransform.offsetMax = new Vector2(-8f, 2f);

        var feedback = rt.gameObject.AddComponent<UIButtonFeedback>();
        feedback.Bind(bg, line, labelText,
            new Color(0f, 0f, 0f, 0.55f), new Color(1f, 0.82f, 0.45f, 0.16f),
            new Color(1f, 1f, 1f, 0.10f), new Color(1f, 0.82f, 0.45f, 0.85f),
            new Color(0.82f, 0.80f, 0.74f, 1f), new Color(1f, 0.92f, 0.66f, 1f));

        return button;
    }
}
