using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 首尾界面的「画」：开始菜单 / 玩法说明 / 胜利结算（ENEMY FELLED）/ 死亡结算（YOU DIED）。
/// 只负责建 UI、显示与动画；状态机与重置流程在 <see cref="GameFlowController"/>。
///
/// 三个界面共用一张 DontDestroyOnLoad Canvas（排序 200，盖在场景 HUD 之上），
/// 因此场景重载时黑场与结算界面不会闪。
/// </summary>
public class GameFlowUI : MonoBehaviour
{
    // ---------- 由 GameFlowController.Build 注入的配置 ----------
    private string gameTitle = "WYnightDemo";
    private string demoLabel = "DEMO";
    private string versionLabel = "";

    private GameFlowController flow;

    // ---------- 基础 ----------
    private Canvas canvas;
    private Image fadeImage;

    // ---------- 开始菜单 ----------
    private GameObject menuRoot;
    private CanvasGroup menuGroup;
    private float menuRevealTime;

    // ---------- 玩法说明 ----------
    private GameObject helpRoot;
    private CanvasGroup helpGroup;

    // ---------- 调试选项（勾选作弊开关；状态在 GameFlowDebugOptions 静态类里） ----------
    private GameObject debugRoot;
    private UIDebugToggle toggleBossNoAI;
    private UIDebugToggle toggleInvincible;
    private UIDebugToggle toggleInfiniteStamina;
    private UIDebugToggle toggleAlwaysFullWill;

    // ---------- 结算（胜利 / 死亡共用） ----------
    private GameObject endRoot;
    private RectTransform bandRect;
    private CanvasGroup bandGroup;
    private CanvasGroup bannerGroup;
    private CanvasGroup buttonsGroup;
    private Text bannerText;
    private Button retryButton;
    private Button quitButton;
    private RectTransform retryRect;
    private RectTransform quitRect;
    private bool endVictory;
    private float endTime;
    private const float BandCenterY = 40f;

    // ---------- 场景 HUD（结算时藏起来，避免血条/失衡条跟 Souls 横幅抢戏） ----------
    private readonly List<Canvas> sceneCanvases = new List<Canvas>();

    // ---------- 黑场 ----------
    private float fadeAlpha = 1f;
    private float fadeTarget = 1f;
    private float fadeSpeed = 3f;

    // ---------- 对外只读状态（验证/调试用） ----------
    public bool IsFading { get { return !Mathf.Approximately(fadeAlpha, fadeTarget); } }
    public bool MenuVisible { get { return menuRoot != null && menuRoot.activeSelf; } }
    public bool HelpVisible { get { return helpRoot != null && helpRoot.activeSelf; } }
    public bool DebugVisible { get { return debugRoot != null && debugRoot.activeSelf; } }
    public bool EndVisible { get { return endRoot != null && endRoot.activeSelf; } }
    public bool EndIsVictory { get { return endVictory; } }
    public Text BannerText { get { return bannerText; } }
    public Button RetryButton { get { return retryButton; } }
    public Button QuitButton { get { return quitButton; } }

    // =====================================================================
    // 构建
    // =====================================================================

    public void Build(GameFlowController owner, string title, string demo, string version)
    {
        flow = owner;
        gameTitle = string.IsNullOrEmpty(title) ? "WYnightDemo" : title;
        demoLabel = string.IsNullOrEmpty(demo) ? "DEMO" : demo;
        versionLabel = version;

        BuildCanvas();
        BuildMenu();
        BuildHelp();
        BuildDebugOptions();
        BuildEndScreen();
        BuildFade();
    }

    private void BuildCanvas()
    {
        var rt = UIFactory.CreateRect("GameFlowCanvas", transform);
        canvas = rt.gameObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 200;   // 场景 HUD 画布（默认 0）之上

        var scaler = rt.gameObject.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        rt.gameObject.AddComponent<GraphicRaycaster>();
    }

    private void BuildMenu()
    {
        var root = UIFactory.CreateRect("MainMenu", canvas.transform);
        UIFactory.Stretch(root);
        menuRoot = root.gameObject;
        menuGroup = menuRoot.AddComponent<CanvasGroup>();

        // 纯黑底（菜单期 timeScale=0，背后世界是静止的，不需要透出来）
        var backdrop = UIFactory.CreateImage(menuRoot.transform, "Backdrop", new Color(0f, 0f, 0f, 1f));
        UIFactory.Stretch(backdrop.rectTransform);

        // 标题
        var title = UIFactory.CreateText(
            menuRoot.transform, "Title", gameTitle, 104,
            new Color(0.91f, 0.87f, 0.78f, 1f), TextAnchor.MiddleCenter,
            UIFactory.Latin, true, true);
        UIFactory.Center(title.rectTransform, new Vector2(0f, 250f), new Vector2(1500f, 140f));
        UIFactory.AddOutline(title, new Color(0f, 0f, 0f, 0.85f), 2f);

        // 标题下的分隔线
        var rule = UIFactory.CreateImage(menuRoot.transform, "TitleRule", new Color(0.72f, 0.58f, 0.32f, 0.55f));
        UIFactory.Center(rule.rectTransform, new Vector2(0f, 185f), new Vector2(760f, 2f));

        // 副标题（DEMO）
        var sub = UIFactory.CreateText(
            menuRoot.transform, "Subtitle", SpaceOut(demoLabel), 32,
            new Color(0.58f, 0.55f, 0.48f, 1f), TextAnchor.MiddleCenter,
            UIFactory.Latin, false, true);
        UIFactory.Center(sub.rectTransform, new Vector2(0f, 143f), new Vector2(900f, 48f));

        // 四个选项（每个选项一个按钮）：开始战斗 / 玩法说明 / 调试选项 / 退出游戏
        var startBtn = UIFactory.CreateButton(menuRoot.transform, "StartButton",
            UIFactory.L("开始战斗", "START GAME"), new Vector2(0f, 20f), new Vector2(460f, 68f), 30);
        startBtn.onClick.AddListener(OnStartClicked);

        var helpBtn = UIFactory.CreateButton(menuRoot.transform, "HelpButton",
            UIFactory.L("玩法说明", "HOW TO PLAY"), new Vector2(0f, -60f), new Vector2(460f, 68f), 30);
        helpBtn.onClick.AddListener(OnHelpClicked);

        var debugBtn = UIFactory.CreateButton(menuRoot.transform, "DebugButton",
            UIFactory.L("调试选项", "DEBUG OPTIONS"), new Vector2(0f, -140f), new Vector2(460f, 68f), 30);
        debugBtn.onClick.AddListener(OnDebugClicked);

        var quitBtn = UIFactory.CreateButton(menuRoot.transform, "QuitButton",
            UIFactory.L("退出游戏", "QUIT GAME"), new Vector2(0f, -220f), new Vector2(460f, 68f), 30);
        quitBtn.onClick.AddListener(OnQuitClicked);

        // 页脚
        if (!string.IsNullOrEmpty(versionLabel))
        {
            var footer = UIFactory.CreateText(
                menuRoot.transform, "Footer", versionLabel, 20,
                new Color(0.34f, 0.33f, 0.32f, 1f), TextAnchor.MiddleCenter,
                UIFactory.UiFont, false, true);
            UIFactory.Center(footer.rectTransform, new Vector2(0f, -470f), new Vector2(1200f, 32f));
        }

        menuRoot.SetActive(false);
    }

    private void BuildHelp()
    {
        var root = UIFactory.CreateRect("HelpPanel", canvas.transform);
        UIFactory.Stretch(root);
        helpRoot = root.gameObject;
        helpGroup = helpRoot.AddComponent<CanvasGroup>();

        var backdrop = UIFactory.CreateImage(helpRoot.transform, "Backdrop", new Color(0f, 0f, 0f, 0.97f));
        UIFactory.Stretch(backdrop.rectTransform);

        var title = UIFactory.CreateText(
            helpRoot.transform, "Title", UIFactory.L("玩法说明", "HOW TO PLAY"), 56,
            new Color(0.91f, 0.87f, 0.78f, 1f), TextAnchor.MiddleCenter, UIFactory.UiFont, false, true);
        UIFactory.Center(title.rectTransform, new Vector2(0f, 396f), new Vector2(1200f, 80f));

        var rule = UIFactory.CreateImage(helpRoot.transform, "TitleRule", new Color(0.72f, 0.58f, 0.32f, 0.45f));
        UIFactory.Center(rule.rectTransform, new Vector2(0f, 345f), new Vector2(980f, 2f));

        string body = UIFactory.L(HelpBodyZh, HelpBodyEn);
        var text = UIFactory.CreateText(
            helpRoot.transform, "Body", body, 26,
            new Color(0.80f, 0.78f, 0.72f, 1f), TextAnchor.UpperLeft, UIFactory.UiFont, false);
        UIFactory.Center(text.rectTransform, new Vector2(0f, 20f), new Vector2(1180f, 560f));
        text.lineSpacing = 1.35f;

        var backBtn = UIFactory.CreateButton(helpRoot.transform, "BackButton",
            UIFactory.L("返回", "BACK"), new Vector2(0f, -420f), new Vector2(320f, 62f), 28);
        backBtn.onClick.AddListener(OnHelpBackClicked);

        helpRoot.SetActive(false);
    }

    /// <summary>
    /// 调试选项页：四个可共存的作弊开关（BOSS 无 AI / 无限血量 / 无限体力 / 常驻满战意）。
    /// 勾选状态存在 <see cref="GameFlowDebugOptions"/> 静态类里（不落盘，每次启动游戏重置）；
    /// 点「开始战斗」后由 <see cref="GameFlowController.ApplyDebugOptions"/> 应用到新一局。
    /// </summary>
    private void BuildDebugOptions()
    {
        var root = UIFactory.CreateRect("DebugPanel", canvas.transform);
        UIFactory.Stretch(root);
        debugRoot = root.gameObject;

        var backdrop = UIFactory.CreateImage(debugRoot.transform, "Backdrop", new Color(0f, 0f, 0f, 0.97f));
        UIFactory.Stretch(backdrop.rectTransform);

        var title = UIFactory.CreateText(debugRoot.transform, "Title",
            UIFactory.L("调试选项", "DEBUG OPTIONS"), 56,
            new Color(0.91f, 0.87f, 0.78f, 1f), TextAnchor.MiddleCenter, UIFactory.UiFont, false, true);
        UIFactory.Center(title.rectTransform, new Vector2(0f, 396f), new Vector2(1200f, 80f));

        var rule = UIFactory.CreateImage(debugRoot.transform, "TitleRule", new Color(0.72f, 0.58f, 0.32f, 0.45f));
        UIFactory.Center(rule.rectTransform, new Vector2(0f, 345f), new Vector2(980f, 2f));

        var hint = UIFactory.CreateText(debugRoot.transform, "Hint",
            UIFactory.L("勾选后点「开始战斗」才会生效；每次打开游戏都会重置（不保存）。多个开关可以同时开启。",
                        "Take effect when the battle starts. Reset on every launch. Options can stack."),
            24, new Color(0.58f, 0.55f, 0.48f, 1f), TextAnchor.MiddleCenter, UIFactory.UiFont, false);
        UIFactory.Center(hint.rectTransform, new Vector2(0f, 292f), new Vector2(1400f, 40f));

        Vector2 rowSize = new Vector2(820f, 64f);
        toggleBossNoAI = UIFactory.CreateDebugToggle(debugRoot.transform, "ToggleBossNoAI",
            UIFactory.L("BOSS 无 AI（不移动、不出招）", "BOSS NO AI (no movement, no attacks)"),
            new Vector2(0f, 180f), rowSize, GameFlowDebugOptions.BossNoAI,
            on => GameFlowDebugOptions.BossNoAI = on);

        toggleInvincible = UIFactory.CreateDebugToggle(debugRoot.transform, "ToggleInvincible",
            UIFactory.L("玩家无限血量（免疫一切伤害）", "PLAYER INFINITE HP (immune to all damage)"),
            new Vector2(0f, 90f), rowSize, GameFlowDebugOptions.PlayerInvincible,
            on => GameFlowDebugOptions.PlayerInvincible = on);

        toggleInfiniteStamina = UIFactory.CreateDebugToggle(debugRoot.transform, "ToggleInfiniteStamina",
            UIFactory.L("玩家无限体力", "PLAYER INFINITE STAMINA"),
            new Vector2(0f, 0f), rowSize, GameFlowDebugOptions.PlayerInfiniteStamina,
            on => GameFlowDebugOptions.PlayerInfiniteStamina = on);

        toggleAlwaysFullWill = UIFactory.CreateDebugToggle(debugRoot.transform, "ToggleAlwaysFullWill",
            UIFactory.L("玩家常驻满战意（200%）", "PLAYER ALWAYS FULL BATTLE WILL (200%)"),
            new Vector2(0f, -90f), rowSize, GameFlowDebugOptions.PlayerAlwaysFullWill,
            on => GameFlowDebugOptions.PlayerAlwaysFullWill = on);

        var backBtn = UIFactory.CreateButton(debugRoot.transform, "BackButton",
            UIFactory.L("返回", "BACK"), new Vector2(0f, -420f), new Vector2(320f, 62f), 28);
        backBtn.onClick.AddListener(OnDebugBackClicked);

        debugRoot.SetActive(false);
    }

    private void BuildEndScreen()
    {
        var root = UIFactory.CreateRect("EndScreen", canvas.transform);
        UIFactory.Stretch(root);
        endRoot = root.gameObject;

        // ---- 水平黑框（横贯全屏的黑带，文字在带内）----
        var bandGroupGo = UIFactory.CreateRect("Band", endRoot.transform);
        bandRect = UIFactory.Center(bandGroupGo, new Vector2(0f, BandCenterY), new Vector2(0f, 210f));
        bandRect.anchorMin = new Vector2(0f, 0.5f);
        bandRect.anchorMax = new Vector2(1f, 0.5f);
        bandRect.pivot = new Vector2(0.5f, 0.5f);
        bandRect.offsetMin = new Vector2(0f, -105f);
        bandRect.offsetMax = new Vector2(0f, 105f);
        bandGroup = bandGroupGo.gameObject.AddComponent<CanvasGroup>();
        bandGroup.alpha = 0f;
        bandGroup.interactable = false;
        bandGroup.blocksRaycasts = false;

        var bandImage = UIFactory.CreateImage(bandGroupGo, "BandFill", new Color(0f, 0f, 0f, 0.94f));
        UIFactory.Stretch(bandImage.rectTransform);

        // 上下两条极淡的边线，让黑带和场景之间有边界感
        var topLine = UIFactory.CreateImage(bandGroupGo, "TopLine", new Color(1f, 1f, 1f, 0.10f));
        topLine.rectTransform.anchorMin = new Vector2(0f, 1f);
        topLine.rectTransform.anchorMax = new Vector2(1f, 1f);
        topLine.rectTransform.pivot = new Vector2(0.5f, 1f);
        topLine.rectTransform.offsetMin = new Vector2(0f, -2f);
        topLine.rectTransform.offsetMax = new Vector2(0f, 0f);

        var bottomLine = UIFactory.CreateImage(bandGroupGo, "BottomLine", new Color(1f, 1f, 1f, 0.10f));
        bottomLine.rectTransform.anchorMin = new Vector2(0f, 0f);
        bottomLine.rectTransform.anchorMax = new Vector2(1f, 0f);
        bottomLine.rectTransform.pivot = new Vector2(0.5f, 0f);
        bottomLine.rectTransform.offsetMin = new Vector2(0f, 0f);
        bottomLine.rectTransform.offsetMax = new Vector2(0f, 2f);

        // ---- 带内大字（金色 ENEMY FELLED / 血色 YOU DIED，白边）----
        var bannerGo = UIFactory.CreateRect("Banner", bandGroupGo);
        UIFactory.Stretch(bannerGo);   // 必须拉满黑框：默认 RectTransform 只有 100x100，文字会被挤爆
        bannerGroup = bannerGo.gameObject.AddComponent<CanvasGroup>();
        bannerGroup.alpha = 0f;
        bannerText = UIFactory.CreateText(
            bannerGo, "BannerText", "", 96,
            new Color(0.86f, 0.70f, 0.36f, 1f), TextAnchor.MiddleCenter,
            UIFactory.Latin, true, true);
        UIFactory.Stretch(bannerText.rectTransform, 40f, 0f, 40f, 0f);
        // 白边：金色字 / 血色字都保留白描边，符合需求「金色白边字」
        UIFactory.AddOutline(bannerText, new Color(0.97f, 0.97f, 0.94f, 0.9f), 3f);

        // ---- 黑框下方的选项 ----
        var buttonsGo = UIFactory.CreateRect("EndButtons", endRoot.transform);
        UIFactory.Stretch(buttonsGo);
        buttonsGroup = buttonsGo.gameObject.AddComponent<CanvasGroup>();
        buttonsGroup.alpha = 0f;

        retryButton = UIFactory.CreateButton(buttonsGo, "RetryButton",
            UIFactory.L("再打一次", "RETRY"), new Vector2(-200f, -170f), new Vector2(360f, 64f), 28);
        retryButton.onClick.AddListener(OnRetryClicked);
        retryRect = (RectTransform)retryButton.transform;

        quitButton = UIFactory.CreateButton(buttonsGo, "QuitButton",
            UIFactory.L("退出游戏", "QUIT GAME"), new Vector2(200f, -170f), new Vector2(360f, 64f), 28);
        quitButton.onClick.AddListener(OnQuitClicked);
        quitRect = (RectTransform)quitButton.transform;

        endRoot.SetActive(false);
    }

    private void BuildFade()
    {
        var img = UIFactory.CreateImage(canvas.transform, "Fade", new Color(0f, 0f, 0f, 1f));
        UIFactory.Stretch(img.rectTransform);
        img.raycastTarget = false;
        fadeImage = img;
        ApplyFade();
    }

    // =====================================================================
    // 显示 / 隐藏
    // =====================================================================

    public void ShowMainMenu()
    {
        if (helpRoot != null) helpRoot.SetActive(false);
        if (debugRoot != null) debugRoot.SetActive(false);
        if (endRoot != null) endRoot.SetActive(false);
        endVictory = false;
        if (menuRoot != null)
        {
            menuRoot.SetActive(true);
            menuRoot.transform.SetAsFirstSibling();   // 排在黑场（Fade 是最后一个子物体）下面
            menuGroup.alpha = 0f;
            menuRevealTime = 0f;
        }
    }

    public void HideMainMenu()
    {
        if (menuRoot != null) menuRoot.SetActive(false);
    }

    public void ShowHelp()
    {
        if (helpRoot == null) return;
        if (menuRoot != null) menuRoot.SetActive(false);   // 说明页挡住的按钮不能被点到
        if (debugRoot != null) debugRoot.SetActive(false);
        helpRoot.SetActive(true);
        helpRoot.transform.SetAsFirstSibling();
        helpGroup.alpha = 1f;
    }

    public void HideHelp()
    {
        if (helpRoot != null) helpRoot.SetActive(false);
    }

    /// <summary>显示调试选项页（勾选状态先从静态开关同步，保证显示=真正会生效的值）。</summary>
    public void ShowDebugOptions()
    {
        if (debugRoot == null) return;
        if (menuRoot != null) menuRoot.SetActive(false);
        if (helpRoot != null) helpRoot.SetActive(false);
        if (endRoot != null) endRoot.SetActive(false);
        debugRoot.SetActive(true);
        debugRoot.transform.SetAsFirstSibling();
        SyncDebugToggles();
    }

    public void HideDebugOptions()
    {
        if (debugRoot != null) debugRoot.SetActive(false);
    }

    /// <summary>把静态开关值刷到勾选控件上（notify=false：不同步回调，避免自激）。</summary>
    private void SyncDebugToggles()
    {
        if (toggleBossNoAI != null) toggleBossNoAI.SetValue(GameFlowDebugOptions.BossNoAI, false);
        if (toggleInvincible != null) toggleInvincible.SetValue(GameFlowDebugOptions.PlayerInvincible, false);
        if (toggleInfiniteStamina != null) toggleInfiniteStamina.SetValue(GameFlowDebugOptions.PlayerInfiniteStamina, false);
        if (toggleAlwaysFullWill != null) toggleAlwaysFullWill.SetValue(GameFlowDebugOptions.PlayerAlwaysFullWill, false);
    }

    /// <summary>胜利结算：黑框 + ENEMY FELLED（金色白边）+ 退出游戏。</summary>
    public void ShowVictory()
    {
        endVictory = true;
        ShowEnd("ENEMY FELLED", new Color(0.86f, 0.70f, 0.36f, 1f));
        retryButton.gameObject.SetActive(false);
        UIFactory.Center(quitRect, new Vector2(0f, -170f), new Vector2(360f, 64f));
    }

    /// <summary>死亡结算：同款黑框 + YOU DIED（血色）+ 再打一次 / 退出游戏。</summary>
    public void ShowDeath()
    {
        endVictory = false;
        ShowEnd("YOU DIED", new Color(0.62f, 0.07f, 0.07f, 1f));
        retryButton.gameObject.SetActive(true);
        UIFactory.Center(retryRect, new Vector2(-200f, -170f), new Vector2(360f, 64f));
        UIFactory.Center(quitRect, new Vector2(200f, -170f), new Vector2(360f, 64f));
    }

    private void ShowEnd(string text, Color color)
    {
        if (endRoot == null) return;
        if (menuRoot != null) menuRoot.SetActive(false);
        if (helpRoot != null) helpRoot.SetActive(false);
        if (debugRoot != null) debugRoot.SetActive(false);
        endRoot.SetActive(true);
        endRoot.transform.SetAsFirstSibling();

        bannerText.text = SpaceOut(text);
        bannerText.color = color;

        endTime = 0f;
        bandGroup.alpha = 0f;
        bannerGroup.alpha = 0f;
        buttonsGroup.alpha = 0f;
        buttonsGroup.interactable = false;
        buttonsGroup.blocksRaycasts = false;
        bannerText.rectTransform.localScale = Vector3.one * 1.06f;
    }

    public void HideEndScreens()
    {
        endVictory = false;
        if (endRoot != null) endRoot.SetActive(false);
    }

    // =====================================================================
    // 场景 HUD
    // =====================================================================

    /// <summary>
    /// 隐藏 / 恢复场景自身的 HUD 画布（血条 / 失衡条 / 战意环 / 受伤红晕等）。
    /// 只碰 ScreenSpaceOverlay 且不属于本流程 Canvas 的画布；场景重载后旧引用自动失效并重新采集。
    /// </summary>
    public void SetSceneHudVisible(bool visible)
    {
        sceneCanvases.RemoveAll(c => c == null);
        if (sceneCanvases.Count == 0)
        {
            Canvas[] all = Object.FindObjectsOfType<Canvas>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Canvas c = all[i];
                if (c == null || c == canvas) continue;
                if (c.transform.IsChildOf(transform)) continue;          // 本流程自己的画布
                if (c.renderMode != RenderMode.ScreenSpaceOverlay) continue;
                sceneCanvases.Add(c);
            }
        }

        for (int i = 0; i < sceneCanvases.Count; i++)
        {
            Canvas c = sceneCanvases[i];
            if (c == null) continue;
            CanvasGroup group = c.GetComponent<CanvasGroup>();
            if (group == null) group = c.gameObject.AddComponent<CanvasGroup>();
            group.alpha = visible ? 1f : 0f;
            group.blocksRaycasts = visible;
            group.interactable = visible;
        }
    }

    // =====================================================================
    // 黑场
    // =====================================================================

    public void SetFade(float alpha)
    {
        fadeAlpha = Mathf.Clamp01(alpha);
        fadeTarget = fadeAlpha;
        ApplyFade();
    }

    public void FadeTo(float target, float duration)
    {
        fadeTarget = Mathf.Clamp01(target);
        if (duration <= 0.0001f)
        {
            fadeAlpha = fadeTarget;
            fadeSpeed = 1f;
        }
        else
        {
            fadeSpeed = Mathf.Abs(fadeTarget - fadeAlpha) / duration;
        }
        ApplyFade();
    }

    private void ApplyFade()
    {
        if (fadeImage == null) return;
        fadeImage.color = new Color(0f, 0f, 0f, fadeAlpha);
        fadeImage.enabled = fadeAlpha > 0.001f;
    }

    // =====================================================================
    // 每帧动画（全部用 unscaled 时间：菜单期 timeScale=0 也要动）
    // =====================================================================

    private void Update()
    {
        UpdateFade();
        UpdateMenuReveal();
        UpdateEndReveal();
    }

    private void UpdateFade()
    {
        if (fadeImage == null) return;
        if (Mathf.Approximately(fadeAlpha, fadeTarget)) return;
        fadeAlpha = Mathf.MoveTowards(fadeAlpha, fadeTarget, fadeSpeed * Time.unscaledDeltaTime);
        ApplyFade();
    }

    private void UpdateMenuReveal()
    {
        if (menuRoot == null || !menuRoot.activeSelf || menuGroup == null) return;
        if (menuGroup.alpha >= 1f) return;
        menuRevealTime += Time.unscaledDeltaTime;
        menuGroup.alpha = Mathf.Clamp01(menuRevealTime / 0.45f);
    }

    private void UpdateEndReveal()
    {
        if (endRoot == null || !endRoot.activeSelf) return;
        endTime += Time.unscaledDeltaTime;

        // 三段时序：黑带先出（0~0.35s）→ 大字（0.18~0.5s）→ 选项（0.5~0.85s）
        float bandT = Mathf.Clamp01(endTime / 0.35f);
        float textT = Mathf.Clamp01((endTime - 0.18f) / 0.32f);
        float btnT = Mathf.Clamp01((endTime - 0.50f) / 0.30f);

        float bandEase = EaseOutCubic(bandT);
        bandGroup.alpha = bandEase;
        bandRect.anchoredPosition = new Vector2(0f, BandCenterY + 14f * (1f - bandEase));

        bannerGroup.alpha = EaseOutCubic(textT);
        bannerText.rectTransform.localScale = Vector3.one * Mathf.Lerp(1.06f, 1f, EaseOutCubic(textT));

        float btnEase = EaseOutCubic(btnT);
        buttonsGroup.alpha = btnEase;
        bool clickable = btnT >= 0.999f;
        buttonsGroup.interactable = clickable;
        buttonsGroup.blocksRaycasts = clickable;
    }

    private static float EaseOutCubic(float t)
    {
        float inv = 1f - Mathf.Clamp01(t);
        return 1f - inv * inv * inv;
    }

    /// <summary>把英文逐字母加空格（ENEMY FELLED → E N E M Y   F E L L E D），做出 Souls 风格的疏排效果。</summary>
    private static string SpaceOut(string src)
    {
        if (string.IsNullOrEmpty(src)) return string.Empty;
        var sb = new StringBuilder(src.Length * 2);
        for (int i = 0; i < src.Length; i++)
        {
            char c = src[i];
            sb.Append(c);
            if (c == ' ') sb.Append(' ');                 // 词间隔再加一个空格
            else if (i < src.Length - 1) sb.Append(' ');  // 字母间插空格
        }
        return sb.ToString();
    }

    // =====================================================================
    // 按钮回调
    // =====================================================================

    private void OnStartClicked() { if (flow != null) flow.StartBattle(); }
    private void OnHelpClicked() { if (flow != null) flow.OpenHelp(); }
    private void OnDebugClicked() { if (flow != null) flow.OpenDebugOptions(); }
    private void OnDebugBackClicked() { if (flow != null) flow.CloseDebugOptions(); }
    private void OnHelpBackClicked() { if (flow != null) flow.CloseHelp(); }
    private void OnRetryClicked() { if (flow != null) flow.RetryBattle(); }
    private void OnQuitClicked() { if (flow != null) flow.QuitGame(); }

    // =====================================================================
    // 玩法说明正文
    // =====================================================================

    private const string HelpBodyZh =
        "移动             W A S D\n" +
        "视角             鼠标移动\n" +
        "普攻             鼠标左键（连点衔接连段）\n" +
        "格挡             鼠标右键（按住；举盾瞬间被命中＝招架）\n" +
        "翻滚             Shift\n" +
        "突刺             E（消耗一层充能，可打断 BOSS 招式）\n" +
        "大招             R（战意满 200% 时发动）\n" +
        "锁定 / 解锁      鼠标中键\n" +
        "释放鼠标         Esc\n" +
        "\n" +
        "战意：命中、格挡、招架、突刺都会积累。满 100% 进入「凌然」，\n" +
        "　　　100% 与 200% 各有一次强化；大招会清空全部战意。\n" +
        "失衡：持续命中削韧。把 BOSS 打进失衡后可处决，伤害大幅提升。\n" +
        "目标：击败 BOSS。";

    private const string HelpBodyEn =
        "MOVE             W A S D\n" +
        "CAMERA           Mouse\n" +
        "ATTACK           Left Mouse (tap to chain combos)\n" +
        "GUARD            Right Mouse (hold; a hit in the raise window = PARRY)\n" +
        "DODGE            Shift\n" +
        "THRUST           E (spends one charge; can interrupt boss moves)\n" +
        "ULTIMATE         R (requires 200% Battle Will)\n" +
        "LOCK / UNLOCK    Middle Mouse\n" +
        "FREE CURSOR      Esc\n" +
        "\n" +
        "BATTLE WILL: gained on hits, guards, parries and thrusts. 100% enters\n" +
        "             FERVOR; both 100% and 200% empower you; ultimate drains it.\n" +
        "IMBALANCE:   keep striking to break poise. An imbalanced boss can be\n" +
        "             executed for heavy damage.\n" +
        "GOAL:        Defeat the boss.";
}
