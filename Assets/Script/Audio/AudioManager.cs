using UnityEngine;

namespace Script.Audio
{
    /// <summary>
    /// BOSS 大剑招式 → 音效类型。
    /// 用户口径（2026-10-20）：BossAttack 那条是"带砸地"的普通攻击音，
    /// **钢铁旋风 / 空中刀波类不能用它**，所以按招式状态分派而不是一刀切。
    /// </summary>
    public enum BossSwingCue
    {
        None = 0,         // 不出声
        GroundSlam = 1,   // 真实砸地招式（BossSalm 音）：Jump_Sweep / FocusR_Attack02 / TurnBack / Counter / Combo1_Attack01/02/03
        FocusAttack = 2,  // 蓄力下砸（FocusR 系列）
        Swing = 3,        // 通用巨剑挥舞（不砸地）：钢铁旋风 / 突刺 / 上挑 / 双上挑
    }

    /// <summary>
    /// 全局音频管理（音效对象池 + 环境/ BGM 循环）。
    /// 挂载位置：场景根物体 <c>AudioManager</c>。
    ///
    /// 设计口径：
    /// - 所有音效 clip 在 Inspector 里按语义字段序列化（名称即语义，见 Assets/Artwork/Sound/）；
    /// - 播放走固定池（sfxVoices 个 AudioSource 轮转），不做 Instantiate/PlayClipAtPoint；
    /// - 全部 2D（spatialBlend=0）：本作战斗是近距离锁定视角，3D 衰减只会让远处的声音"消失"；
    /// - 调用方一律用 <see cref="Get"/> 懒查找，未挂载/未配 clip 时静默降级（红线：音频异常不得影响战斗）。
    ///
    /// 素材口径（2026-10-20）：工程内音效全部来自用户提供的 14 条素材，
    /// 统一放在 Assets/Artwork/Sound/ 下；音量已由 Probe/_make_sfx_normalized.py 归一化到 RMS≈0.10，
    /// 接线统一用 **Sound/Normalized/** 里的副本（原始资产保持不动）。
    /// </summary>
    public class AudioManager : MonoBehaviour
    {
        private static AudioManager instance;

        /// <summary>懒查找（不依赖执行顺序；组件未挂载时返回 null，调用方需判空）。</summary>
        public static AudioManager Get()
        {
            if (instance != null) return instance;
            instance = FindObjectOfType<AudioManager>(true);
            return instance;
        }

        [Header("玩家音效（Assets/Artwork/Sound；默认 Normalized，加响版用原始源文件）")]
        [Tooltip("玩家普攻挥刀（A1~A4 共用，靠 segmentPitch 分档；最后一下不再特殊处理）")]
        [SerializeField] private AudioClip playerAttack;
        [Tooltip("E 突刺")]
        [SerializeField] private AudioClip playerSkillThrust;
        [Tooltip("处决第三段「拔出」专用音（PlayerExecution2，2026-10-21 新增）")]
        [SerializeField] private AudioClip playerExecution2;
        [Tooltip("处决 48f 拔出专用【加响版】：建议接未归一化的 PlayerExecution2.WAV 原文件（比 Normalized 约 +5dB）；留空回退 playerExecution2")]
        [SerializeField] private AudioClip playerExecution2Loud;
        [Tooltip("处决 32f 降调受击专用【加响版】：建议接未归一化的 Hit.WAV 原文件（比 Normalized 约 +10dB）；留空回退 hitCut")]
        [SerializeField] private AudioClip executionHitLowClip;
        [Tooltip("旧处决长音：2026-10-21 起禁用（改为按动画三段分别播放），字段保留仅供回滚")]
        [SerializeField] private AudioClip playerExecution;
        [Tooltip("翻滚 whoosh")]
        [SerializeField] private AudioClip roll;

        [Header("防御音效")]
        [Tooltip("格挡命中（玩家格挡成功 / BOSS 举盾接住 共用一条）")]
        [SerializeField] private AudioClip guardBlock;
        [Tooltip("格挡建立（抬守姿瞬间）：招架改判窗口起点的听觉提示")]
        [SerializeField] private AudioClip guardEstablish;
        [Tooltip("招架（明亮金属长鸣）")]
        [SerializeField] private AudioClip guardParry;
        [Tooltip("BOSS 举盾被技能直接破防（Defense_Broken）专用音。配置位置：Assets/Artwork/Sound/。" +
                 "⚠ 目前工程里【没有】这条素材 ⇒ 留空 = 破防时静音（用户 2026-10-22 口径：没有就直接不播），" +
                 "以后补了素材拖进来即生效，不会退回去播格挡音")]
        [SerializeField] private AudioClip guardBreak;

        [Header("BOSS 音效")]
        [Tooltip("BOSS 普通攻击/砸地音（用户 2026-10-22 新增 BossSalm；替代旧 BossAttack）")]
        [SerializeField] private AudioClip bossSlamAttack;
        [Tooltip("蓄力下砸的蓄力段（FocusEnergy 起手）")]
        [SerializeField] private AudioClip bossFocusAttack;
        [Tooltip("空中攻击发出的刀波（每发一枚波响一次）")]
        [SerializeField] private AudioClip bossBladeWave;
        [Tooltip("通用巨剑挥舞（不砸地）：钢铁旋风 / 突刺 / 上挑 / 双上挑都用它")]
        [SerializeField] private AudioClip bossSwingNoGround;
        [Tooltip("BOSS 失衡（削韧打满）")]
        [SerializeField] private AudioClip unbalanced;

        [Header("战意 / 待补素材")]
        [Tooltip("战意 0→100%（第一次进入凌然）")]
        [SerializeField] private AudioClip willActivate100;
        [Tooltip("战意 100→200%（进入冰档）")]
        [SerializeField] private AudioClip willActivate200;
        [Tooltip("命中「呲」声（待补素材：用户暂未提供，留空则命中无声）")]
        [SerializeField] private AudioClip hitCut;
        [Tooltip("大招乱舞每段短 whoosh（待补素材，留空则无声）")]
        [SerializeField] private AudioClip ultimateWhoosh;
        [Tooltip("大招收尾（PlayerUltFinish，在乱舞收尾阶段播放；Normalized 副本前 1.5s -10dB、主体 -6dB）")]
        [SerializeField] private AudioClip playerUltFinish;
        [Tooltip("环境 loop（雨天/风声等，待补素材）")]
        [SerializeField] private AudioClip ambientRain;
        [Tooltip("战斗 BGM loop（待补素材）")]
        [SerializeField] private AudioClip bgmBattle;

        [Header("音量 / 平衡（0~1，素材已统一 RMS，可直接当推子用）")]
        [Tooltip("总音效音量")]
        [Range(0f, 1f)] [SerializeField] private float sfxVolume = 0.85f;
        [Tooltip("普攻挥刀（A1~A4）")]
        [Range(0f, 1f)] [SerializeField] private float volSwing = 0.80f;
        [Tooltip("普通攻击挥刀相对 volSwing 的增益（2026-10-22 用户：空挥音效 -5dB；处决挥刀不乘此值）")]
        [Range(0f, 1f)] [SerializeField] private float normalSwingScale = 0.5623f;
        [Tooltip("突刺")]
        [Range(0f, 1f)] [SerializeField] private float volSkill = 0.85f;
        [Tooltip("处决拔出（PlayerExecution2）")]
        [Range(0f, 1f)] [SerializeField] private float volExecution = 0.90f;
        [Tooltip("大招收尾（PlayerUltFinish）")]
        [Range(0f, 1f)] [SerializeField] private float volUltFinish = 1f;
        [Tooltip("翻滚")]
        [Range(0f, 1f)] [SerializeField] private float volRoll = 0.70f;
        [Tooltip("格挡命中")]
        [Range(0f, 1f)] [SerializeField] private float volBlock = 0.85f;
        [Tooltip("招架")]
        [Range(0f, 1f)] [SerializeField] private float volParry = 0.95f;
        [Tooltip("格挡建立（刻意比其它轻）")]
        [Range(0f, 1f)] [SerializeField] private float volGuardEstablish = 0.40f;
        [Tooltip("BOSS 举盾被破防（guardBreak 素材；留空则静音，本值无效）")]
        [Range(0f, 1f)] [SerializeField] private float volGuardBreak = 0.90f;
        [Tooltip("BOSS 砸地普攻")]
        [Range(0f, 1f)] [SerializeField] private float volBossSlam = 0.90f;
        [Tooltip("BOSS 蓄力")]
        [Range(0f, 1f)] [SerializeField] private float volBossFocus = 0.85f;
        [Tooltip("BOSS 刀波")]
        [Range(0f, 1f)] [SerializeField] private float volBossBladeWave = 0.80f;
        [Tooltip("BOSS 通用挥舞（旋风/突刺/上挑/双上挑）")]
        [Range(0f, 1f)] [SerializeField] private float volBossSwing = 0.85f;
        [Tooltip("BOSS 失衡")]
        [Range(0f, 1f)] [SerializeField] private float volUnbalanced = 0.75f;
        [Tooltip("BOSS 失衡音播放倍率（1=原速；0.7 = 放慢到 0.7x，音调同时变低）——用户 2026-10-20 口径")]
        [Range(0.3f, 1.5f)] [SerializeField] private float unbalancedPitch = 0.7f;
        [Tooltip("战意激活音量（2026-10-22 用户：0→100 / 100→200 两档都 +5dB，0.142→0.2525）")]
        [Range(0f, 1f)] [SerializeField] private float volWill = 0.2525f;
        [Tooltip("命中「呲」")]
        [Range(0f, 1f)] [SerializeField] private float volHit = 0.90f;
        [Tooltip("玩家击中 BOSS 的命中音相对 volHit 的倍率：0.5623 = -5dB（2026-10-21 用户口径；玩家自己被打不变）")]
        [Range(0f, 1f)] [SerializeField] private float playerHitToBossScale = 0.5623f;

        [Header("连段音高弧线（A1~A4）")]
        [Tooltip("A1~A4 各自的 pitch 档位：形成连段音高下行弧线。数组长度不足时回落到 1")]
        [SerializeField] private float[] segmentPitch = { 1.04f, 1.00f, 0.96f, 0.91f };
        [Tooltip("每刀再叠一层随机抖动（± 该值），避免同一段重复听感完全一致")]
        [SerializeField] private float segmentPitchJitter = 0.03f;
        [Tooltip("玩家被打时「呲」声的音高倍率（<1 更闷）")]
        [SerializeField] private float hurtHitPitch = 0.82f;
        [Tooltip("BOSS 举盾接住玩家攻击时的音高倍率（<1 体现大剑质量差）")]
        [SerializeField] private float bossGuardPitch = 0.85f;
        [Tooltip("处决 32f 的 BOSS 受击音 pitch（<1 更低沉）")]
        [Range(0.5f, 1.2f)] [SerializeField] private float executionHitLowPitch = 0.75f;

        [Header("大招音频（2026-10-22：声音变闷 + 轻微回声 + BGM 压低 -12dB + 雨声 +15dB）")]
        [Tooltip("总开关：开大期间是否作用这套音画联动")]
        [SerializeField] private bool ultimateAudioFx = true;
        [Tooltip("音效低通截止频率（Hz）：只削高频、不动音量。650 太低——受击「呲」与 PlayerUltFinish 的高频瞬态被砍掉 30dB 以上，" +
                 "听起来就是「听不见了」；2200 ≈ 明显变闷但内容还在（用户 2026-10-22 二轮口径：只变低沉、音量不变）；想更闷可 1200~1800")]
        [SerializeField] private float muffleCutoff = 2200f;
        [Tooltip("低通共振 Q（1 = 标准二阶；0.7 更平缓无峰）")]
        [Range(0.1f, 5f)] [SerializeField] private float muffleResonance = 0.7f;
        [Tooltip("权重 0 时的截止频率（Hz）：取 22000 = 人耳听不出衰减，等于不滤")]
        [SerializeField] private float muffleBypassCutoff = 22000f;
        [Tooltip("轻微回声（「世界停止的领域」感）：给音效池每个声道挂一个 AudioEchoFilter")]
        [SerializeField] private bool ultimateEcho = true;
        [Tooltip("回声间隔（秒）：0.15~0.25 像空间反射，>0.35 会变成明显的「重复一句」")]
        [SerializeField] private float echoDelay = 0.18f;
        [Tooltip("回声衰减比（0~1）：越小回声消失越快；0.28 ≈ 回荡两三下")]
        [Range(0f, 1f)] [SerializeField] private float echoDecay = 0.28f;
        [Tooltip("回声湿声比例（0~1）：0.2~0.3 = 轻微回声；1 = 只剩回声")]
        [Range(0f, 1f)] [SerializeField] private float echoWet = 0.24f;
        [Tooltip("进入渐变时长（秒，真实时间）：对齐蓄力 2.17s —— 蓄力期 BGM 渐消、雨声渐大、声音渐闷，斩击前到位")]
        [SerializeField] private float ultAudioFadeIn = 2f;
        [Tooltip("恢复渐变时长（秒，真实时间）：用户口径 = 0.5s（尾段伤害结算后 0.5s 内全部恢复）")]
        [SerializeField] private float ultAudioFadeOut = 0.5f;
        [Tooltip("大招期间 BGM 至多降低多少 dB（用户 2026-10-22 三轮口径：不再消失，最多 -12dB；0 = 不降）")]
        [Range(0f, 60f)] [SerializeField] private float ultBgmDuckDb = 12f;
        [Tooltip("大招期间雨声（环境音）增益（dB）：+10 ≈ 放大约 3.16 倍（用户口径）")]
        [SerializeField] private float ultAmbientBoostDb = 15f;

        [Header("对象池")]
        [Tooltip("音效并发声道数")]
        [SerializeField] private int sfxVoices = 10;
        [Tooltip("同一 cue 的最小重触发间隔（秒）：防风波/连击糊成一片")]
        [SerializeField] private float minRetriggerInterval = 0.045f;

        [Header("环境 / BGM")]
        [Tooltip("场景一加载就自动播（默认关：由 GameFlowController 在「开始战斗」淡入完成后统一拉起）")]
        [SerializeField] private bool playAmbientOnStart = false;
        [Tooltip("晴天不需要环境音时取消勾选")]
        [SerializeField] private bool ambientEnabled = true;
        [Tooltip("环境音量")]
        [Range(0f, 1f)] [SerializeField] private float ambientVolume = 0.0452f;
        [Tooltip("环境音循环交叉淡入时长（秒）：在音频结束前这么久就开始与下一遍交替淡入，" +
                 "消除循环接缝。用户口径 = 1s")]
        [SerializeField] private float ambientCrossfade = 1f;
        [Tooltip("与 playAmbientOnStart 同理")]
        [SerializeField] private bool playBgmOnStart = false;
        [Tooltip("BGM 音量")]
        [Range(0f, 1f)] [SerializeField] private float bgmVolume = 0.33f;
        [Tooltip("BGM 播完后的间隔（秒）：用户口径 = 2s —— 播完等 2 秒再从头播（不是无缝 loop）")]
        [SerializeField] private float bgmRepeatGap = 2f;
        [Tooltip("BGM 淡入时长（秒）：由 BOSS 触发 noticePlayer 时才起播，用 2s 淡入更自然")]
        [SerializeField] private float bgmFadeDuration = 2f;
        [Tooltip("开局淡入时长（秒，unscaled）：0 = 直接到位")]
        [SerializeField] private float startFadeDuration = 1.2f;

        [Header("调试")]
        [Tooltip("播放时打日志（默认关）")]
        [SerializeField] private bool debugLogAudio;

        private AudioSource[] voices;
        private int voiceCursor;
        private AudioSource ambientA;          // 环境音双路：循环接缝两端交替淡入
        private AudioSource ambientB;
        private float ambientMaster = 1f;      // 开局淡入用（0→1），乘到两路音量上
        private AudioSource bgmSource;
        private string lastCue;
        private Coroutine fadeRoutine;
        private Coroutine bgmRoutine;
        private Coroutine bgmFadeRoutine;
        private Coroutine ambientRoutine;
        // 大招音频：音效池每个声道挂低通 + 回声（权重 0 时组件禁用 ⇒ 零 CPU）；
        // 权重同时驱动 BGM 压低与环境音放大（雨声 +N dB）
        private readonly System.Collections.Generic.List<AudioLowPassFilter> muffleFilters
            = new System.Collections.Generic.List<AudioLowPassFilter>();
        private readonly System.Collections.Generic.List<AudioEchoFilter> echoFilters
            = new System.Collections.Generic.List<AudioEchoFilter>();
        private float ultAudioWeight;          // 0 = 常态，1 = 大招完全生效
        private bool ultAudioOn;               // 由大招协程 Begin/End 控制（不跟 isUltimate 走：尾段伤害结算即恢复）
        private float ultAmbientScale = 1f;    // 环境音（雨）当前倍率，AmbientLoopRoutine 每帧乘它
        // 按 cue 名独立节流：全局时间戳会让两个不同 cue 互相吞掉（刀波曾被蓄力音吞掉）
        private readonly System.Collections.Generic.Dictionary<string, float> lastCueTime
            = new System.Collections.Generic.Dictionary<string, float>();

        private void Awake()
        {
            instance = this;
            BuildPool();
            BuildUltimateAudio();
        }

        private void Update()
        {
            TickUltimateAudio();
        }

        private void Start()
        {
            if (playAmbientOnStart || playBgmOnStart) StartBattleAudio();
        }

        private void BuildPool()
        {
            voices = new AudioSource[Mathf.Max(1, sfxVoices)];
            for (int i = 0; i < voices.Length; i++)
            {
                var go = new GameObject("SfxVoice" + i);
                go.transform.SetParent(transform, false);
                var src = go.AddComponent<AudioSource>();
                src.playOnAwake = false;
                src.spatialBlend = 0f;
                src.loop = false;
                src.volume = 1f;
                voices[i] = src;
            }
            // 环境音用两路交替：在结束前 ambientCrossfade 秒开始交叉淡入，接缝听不出来
            ambientA = CreateLoopSource("AmbientA", ambientRain, 0f);
            ambientB = CreateLoopSource("AmbientB", ambientRain, 0f);
            ambientA.loop = false;
            ambientB.loop = false;
            bgmSource = CreateLoopSource("BgmBattle", bgmBattle, bgmVolume);
            bgmSource.loop = false;   // BGM 不走 AudioSource.loop：播完要留 bgmRepeatGap 秒空白再重播
        }

        private AudioSource CreateLoopSource(string name, AudioClip clip, float volume)
        {
            var go = new GameObject(name);
            go.transform.SetParent(transform, false);
            var src = go.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.spatialBlend = 0f;
            src.loop = true;
            src.clip = clip;
            src.volume = volume;
            return src;
        }

        // ===================== 大招音频（变闷 + 回声 + BGM 消失 + 雨声放大） =====================

        /// <summary>
        /// 大招音频**开始**（由 <see cref="PlayerUltimateSkill"/> 在按 R 起演出时调）：
        /// 蓄力期（ultAudioFadeIn 2s）内 BGM 渐消、雨声渐强 +ultAmbientBoostDb、音效渐闷并带轻微回声。
        /// </summary>
        public void BeginUltimateAudio()
        {
            if (!ultimateAudioFx) return;
            ultAudioOn = true;
        }

        /// <summary>
        /// 大招音频**收尾**（用户在「尾段伤害结算」后调）：0.5s（ultAudioFadeOut）内把 BGM / 雨声 / 低通
        /// 全部恢复到常态。幂等；即使大招被异常打断也由协程兜底调用，不会把 BGM 永久压在 0。
        /// </summary>
        public void EndUltimateAudio()
        {
            ultAudioOn = false;
        }

        /// <summary>当前是否处在大招音频区间（调试/探针用）。</summary>
        public bool IsUltimateAudioActive { get { return ultAudioOn; } }
        /// <summary>大招音频权重 0~1（调试/探针用）。</summary>
        public float UltimateAudioWeight { get { return ultAudioWeight; } }
        /// <summary>环境音当前倍率（大招期 = 10^(dB/20)；常态 1）。</summary>
        public float AmbientUltimateScale { get { return ultAmbientScale; } }

        /// <summary>给音效池每个声道挂低通 + 回声（初始禁用）。环境两路 / BGM 不挂：
        /// 它们各自有音量自动化（BGM 归零、雨声放大），再压高频反而听不清「雨变大」。</summary>
        private void BuildUltimateAudio()
        {
            if (!ultimateAudioFx) return;
            muffleFilters.Clear();
            echoFilters.Clear();
            if (voices == null) return;
            for (int i = 0; i < voices.Length; i++)
            {
                AudioSource src = voices[i];
                if (src == null) continue;

                AudioLowPassFilter lp = src.GetComponent<AudioLowPassFilter>();
                if (lp == null) lp = src.gameObject.AddComponent<AudioLowPassFilter>();
                lp.cutoffFrequency = Mathf.Max(10f, muffleBypassCutoff);
                lp.lowpassResonanceQ = Mathf.Clamp(muffleResonance, 0.1f, 5f);
                lp.enabled = false;
                muffleFilters.Add(lp);

                AudioEchoFilter ec = src.GetComponent<AudioEchoFilter>();
                if (ec == null) ec = src.gameObject.AddComponent<AudioEchoFilter>();
                ec.delay = Mathf.Clamp(echoDelay, 10f, 5000f);
                ec.decayRatio = Mathf.Clamp01(echoDecay);
                ec.wetMix = 0f;
                ec.dryMix = 1f;                 // 干声原样保留 ⇒ 音量不变（用户口径）
                ec.enabled = false;
                echoFilters.Add(ec);
            }
        }

        /// <summary>每帧推进权重（真实时间）：上升按 ultAudioFadeIn、下降按 ultAudioFadeOut。</summary>
        private void TickUltimateAudio()
        {
            float target = ultAudioOn ? 1f : 0f;
            if (Mathf.Approximately(ultAudioWeight, target)) return;
            float dur = target > ultAudioWeight ? ultAudioFadeIn : ultAudioFadeOut;
            ultAudioWeight = Mathf.MoveTowards(ultAudioWeight, target, Time.unscaledDeltaTime / Mathf.Max(0.01f, dur));
            ApplyUltimateAudio(ultAudioWeight);
        }

        /// <summary>
        /// 把权重写进三处：
        /// ① 音效池：低通截止频率（对数插值，22000 → muffleCutoff）+ 回声湿声（干声不动 ⇒ 音量不变）；
        /// ② BGM：音量 = bgmVolume × 10^(-ultBgmDuckDb×w/20)（默认 -12dB ≈ ×0.251，不再消失）；
        /// ③ 环境音：倍率 = 10^(ultAmbientBoostDb×w/20)，由 AmbientLoopRoutine 每帧乘上（默认 +15dB ≈ ×5.62）。
        /// </summary>
        private void ApplyUltimateAudio(float w)
        {
            w = Mathf.Clamp01(w);
            bool on = w > 0.001f;

            float cutoff = Mathf.Exp(Mathf.Lerp(
                Mathf.Log(Mathf.Max(10f, muffleBypassCutoff)),
                Mathf.Log(Mathf.Max(20f, muffleCutoff)),
                w));
            for (int i = 0; i < muffleFilters.Count; i++)
            {
                AudioLowPassFilter f = muffleFilters[i];
                if (f == null) continue;
                f.cutoffFrequency = cutoff;
                f.lowpassResonanceQ = Mathf.Clamp(muffleResonance, 0.1f, 5f);
                if (f.enabled != on) f.enabled = on;
            }

            for (int i = 0; i < echoFilters.Count; i++)
            {
                AudioEchoFilter e = echoFilters[i];
                if (e == null) continue;
                e.wetMix = ultimateEcho ? echoWet * w : 0f;
                e.dryMix = 1f;
                bool eon = ultimateEcho && w > 0.001f;
                if (e.enabled != eon) e.enabled = eon;
            }

            // 雨声：+ultAmbientBoostDb×w 的线性幅度（AudioSource.volume 上限 1，故再夹一次）
            ultAmbientScale = Mathf.Pow(10f, ultAmbientBoostDb * w / 20f);

            // BGM：最多降 ultBgmDuckDb×w 的 dB（0dB = 原样；-12dB ≈ ×0.251），不再归零
            if (bgmSource != null)
                bgmSource.volume = Mathf.Clamp01(bgmVolume * Mathf.Pow(10f, -ultBgmDuckDb * w / 20f));
        }

        // ===================== 玩家 =====================

        /// <summary>
        /// 普攻挥刀。segment=1~4 全部走同一条 playerAttack，只按 segmentPitch 分档；
        /// 2026-10-21 用户口径：最后一段不再特殊处理（普通挥刀音）。
        /// </summary>
        public void PlayKatanaSwing(int segment)
        {
            float p = 1f;
            if (segmentPitch != null && segmentPitch.Length > 0)
            {
                int idx = Mathf.Clamp(segment - 1, 0, segmentPitch.Length - 1);
                p = segmentPitch[idx];
            }
            p *= 1f + Random.Range(-segmentPitchJitter, segmentPitchJitter);
            Play(playerAttack, volSwing * Mathf.Clamp01(normalSwingScale), p, "SwingA" + segment, false);
        }

        /// <summary>E 突刺。</summary>
        public void PlayThrust() { Play(playerSkillThrust, volSkill, Random.Range(0.98f, 1.02f), "Thrust", false); }

        /// <summary>翻滚。</summary>
        public void PlayDodge() { Play(roll, volRoll, Random.Range(0.96f, 1.04f), "Roll", false); }

        /// <summary>处决 12f：玩家普通攻击挥刀音。</summary>
        public void PlayExecutionSwing() { Play(playerAttack, volSwing, 1f, "ExecSwing", false); }

        /// <summary>处决 13f：BOSS 受击音（Hit 原调）。</summary>
        public void PlayExecutionHit() { Play(hitCut, volHit, 1f, "ExecHit", false); }

        /// <summary>
        /// 处决 32f：BOSS 受击音降调（更低沉）。
        /// 单独 +10dB：优先用未归一化的 Hit.WAV 原文件（RMS 约为 Normalized 的 2.9 倍），
        /// 再配 volHit（不再乘 0.9），相对旧版约 +10dB；留空则回退 hitCut。
        /// </summary>
        public void PlayExecutionHitLow()
        {
            AudioClip clip = executionHitLowClip != null ? executionHitLowClip : hitCut;
            Play(clip, volHit, executionHitLowPitch, "ExecHitLow", false);
        }

        /// <summary>
        /// 处决 48f：PlayerExecution2（拔出）。
        /// 单独 +5dB：优先用未归一化的 PlayerExecution2.WAV 原文件（RMS 约为 Normalized 的 1.9 倍）。
        /// </summary>
        public void PlayExecutionPullout()
        {
            AudioClip clip = playerExecution2Loud != null ? playerExecution2Loud : playerExecution2;
            Play(clip, volExecution, 1f, "ExecPullout", false);
        }

        /// <summary>旧处决长音（2026-10-21 起禁用，保留字段仅供回滚/调试读取）。</summary>
        public AudioClip LegacyExecutionClip { get { return playerExecution; } }

        /// <summary>大招乱舞每段短 whoosh（素材待补，留空则静默）。</summary>
        public void PlayUltimateWhoosh() { Play(ultimateWhoosh, volSwing * 0.9f, Random.Range(0.9f, 1.1f), "UltWhoosh", true); }

        /// <summary>
        /// 大招收尾：乱舞收尾阶段播放 PlayerUltFinish。
        /// 前 1.5s 的 -10dB 已在 Normalized 副本里离线处理（见 Probe/_attenuate_ultfinish_intro.py），
        /// 运行时直接整条播放，避免逐帧改音量在 1.5s 处产生爆点。
        /// </summary>
        public void PlayUltimateFinish() { Play(playerUltFinish, volUltFinish, 1f, "UltFinish", false); }

        /// <summary>命中「呲」声。playerAttacking=false 时为玩家被打。</summary>
        public void PlayHitCut(bool playerAttacking)
        {
            // 玩家击中 BOSS：相对 volHit 再降 5dB（0.5623×，2026-10-21 用户口径）；
            // 玩家自己被打保持原 volHit。
            float volume = playerAttacking ? volHit * playerHitToBossScale : volHit;
            Play(hitCut, volume,
                 playerAttacking ? Random.Range(0.97f, 1.05f) : hurtHitPitch * Random.Range(0.98f, 1.02f),
                 playerAttacking ? "HitCut" : "HurtHit", false);
        }

        // ===================== 防御 =====================

        /// <summary>格挡命中。isBoss=true 表示 BOSS 举盾接住（降调）；extraPitch&lt;1 用于破防（更沉）。</summary>
        public void PlayGuardBlock(bool isBoss, float extraPitch = 1f)
        {
            float p = isBoss ? bossGuardPitch : Random.Range(0.97f, 1.03f);
            Play(guardBlock, volBlock, p * extraPitch, isBoss ? "BossGuard" : "GuardBlock", false);
        }

        /// <summary>格挡建立（抬守姿）。</summary>
        public void PlayGuardEstablish() { Play(guardEstablish, volGuardEstablish, Random.Range(0.98f, 1.02f), "GuardEstablish", false); }

        /// <summary>招架。</summary>
        public void PlayGuardParry() { Play(guardParry, volParry, Random.Range(0.99f, 1.03f), "Parry", false); }

        /// <summary>
        /// BOSS 举盾被**破防**（玩家技能直接破盾）：走破防专用音，
        /// **不再播格挡音**（用户 2026-10-22：技能打在防御上就是直接破防，播格挡音是错的）。
        /// 工程里没有破防素材时 <see cref="guardBreak"/> 为空 ⇒ 直接静音（用户口径：没有就不播）。
        /// </summary>
        public void PlayGuardBreak()
        {
            if (guardBreak == null)
            {
                if (debugLogAudio) Debug.Log("[AudioManager] GuardBreak 无素材 ⇒ 静音");
                return;
            }
            Play(guardBreak, volGuardBreak, Random.Range(0.98f, 1.02f), "GuardBreak", false);
        }

        // ===================== BOSS =====================

        /// <summary>按招式类型播放 BOSS 大剑音效（旋风链等传 None = 静音）。</summary>
        public void PlayBossSwingCue(BossSwingCue cue)
        {
            switch (cue)
            {
                case BossSwingCue.GroundSlam:
                    Play(bossSlamAttack, volBossSlam, Random.Range(0.96f, 1.04f), "BossSlam", false);
                    break;
                case BossSwingCue.FocusAttack:
                    Play(bossFocusAttack, volBossFocus, 1f, "BossFocus", false);
                    break;
                case BossSwingCue.Swing:
                    Play(bossSwingNoGround, volBossSwing, Random.Range(0.97f, 1.03f), "BossSwing", false);
                    break;
                default:
                    break; // None：不出声（钢铁旋风 / 突刺 / 空中攻击等）
            }
        }

        /// <summary>兼容旧调用：等同砸地普攻。</summary>
        public void PlayBossSwing() { PlayBossSwingCue(BossSwingCue.GroundSlam); }

        /// <summary>蓄力起手（FocusEnergy 起手那一帧调用一次，不按节拍重复）。</summary>
        public void PlayBossFocus() { PlayBossSwingCue(BossSwingCue.FocusAttack); }

        /// <summary>空中攻击每发刀波生成时调用。</summary>
        public void PlayBossBladeWave() { Play(bossBladeWave, volBossBladeWave, Random.Range(0.97f, 1.03f), "BossBladeWave", true); }

        /// <summary>BOSS 失衡（削韧打满）。0.7x 播放 ⇒ 同时变慢变低，符合用户口径。</summary>
        public void PlayUnbalanced() { Play(unbalanced, volUnbalanced, unbalancedPitch, "Unbalanced", false); }

        /// <summary>BOSS 大剑「起始挥砍」音（不砸地那条）：动画一开始就响（用户口径 1）。</summary>
        public void PlayBossSwingStart()
        {
            Play(bossSwingNoGround, volBossSwing, Random.Range(0.97f, 1.03f), "BossSwingStart", false);
        }

        /// <summary>BOSS 大剑「砸地」音：由调用方算好延迟，让它刚好覆盖动画收尾段（用户口径 3）。</summary>
        public void PlayBossSlam()
        {
            Play(bossSlamAttack, volBossSlam, Random.Range(0.96f, 1.04f), "BossSlam", false);
        }

        /// <summary>砸地音长度（秒）：调用方用它算「剩余时长 − 音效时长」的对齐延迟。</summary>
        public float BossSlamClipLength { get { return bossSlamAttack != null ? bossSlamAttack.length : 1.25f; } }

        /// <summary>玩家挥刀音长度（秒）：A1~A4 全部走同一条 playerAttack。</summary>
        public float KatanaSwingClipLength(int segment)
        {
            return playerAttack != null ? playerAttack.length : 0.6f;
        }

        /// <summary>突刺音长度（秒）：供玩家突刺的尾段对齐算延迟。</summary>
        public float ThrustClipLength { get { return playerSkillThrust != null ? playerSkillThrust.length : 1.44f; } }

        /// <summary>某类招式音效的长度（秒）：供「尾段对齐」算起播延迟。</summary>
        public float BossCueClipLength(BossSwingCue cue)
        {
            AudioClip c = null;
            switch (cue)
            {
                case BossSwingCue.GroundSlam: c = bossSlamAttack; break;
                case BossSwingCue.FocusAttack: c = bossFocusAttack; break;
                case BossSwingCue.Swing: c = bossSwingNoGround; break;
            }
            return c != null ? c.length : 1.25f;
        }

        // ===================== 战意 =====================

        /// <summary>战意激活。tier=1 → 0→100%；tier=2 → 100→200%。</summary>
        public void PlayWillActivate(int tier)
        {
            if (tier >= 2) Play(willActivate200 != null ? willActivate200 : willActivate100, volWill, 1f, "Will200", false);
            else Play(willActivate100, volWill, 1f, "Will100", false);
        }

        // ===================== 环境 / BGM =====================

        public void PlayAmbient()
        {
            if (!ambientEnabled || ambientRain == null) return;
            ambientMaster = 1f;
            StartAmbientRoutine();
        }

        public void PlayBgm()
        {
            if (bgmSource == null || bgmBattle == null) return;
            bgmSource.volume = bgmVolume;
            StartBgmRoutine();
        }

        /// <summary>开局音效：环境 + BGM 从 0 淡入（由 GameFlowController 在转场淡入结束后调用）。</summary>
        public void StartBattleAudio()
        {
            if (ambientEnabled && ambientRain != null)
            {
                ambientMaster = 0f;                 // 由 FadeInAudioRoutine 抬到 1
                StartAmbientRoutine();
            }
            // BGM 不在这里起：等 BOSS 触发 noticePlayer 时由 StartBattleBgm() 拉起（用户 2026-10-20 口径）
            if (fadeRoutine != null) StopCoroutine(fadeRoutine);
            if (startFadeDuration <= 0.01f)
            {
                ambientMaster = 1f;
                return;
            }
            fadeRoutine = StartCoroutine(FadeInAudioRoutine());
        }

        /// <summary>回开始界面时收掉环境音。</summary>
        public void StopBattleAudio()
        {
            if (fadeRoutine != null) { StopCoroutine(fadeRoutine); fadeRoutine = null; }
            if (bgmRoutine != null) { StopCoroutine(bgmRoutine); bgmRoutine = null; }
            if (bgmFadeRoutine != null) { StopCoroutine(bgmFadeRoutine); bgmFadeRoutine = null; }
            if (ambientRoutine != null) { StopCoroutine(ambientRoutine); ambientRoutine = null; }
            if (ambientA != null && ambientA.isPlaying) ambientA.Stop();
            if (ambientB != null && ambientB.isPlaying) ambientB.Stop();
            if (bgmSource != null && bgmSource.isPlaying) bgmSource.Stop();
        }

        /// <summary>
        /// 只停战斗 BGM、**保留环境音（雨声）**：
        /// 调试选项「BOSS 无 AI」用 —— BOSS 不进战就不该有 BGM，但雨天环境要留着。
        /// </summary>
        public void StopBattleBgm()
        {
            if (bgmRoutine != null) { StopCoroutine(bgmRoutine); bgmRoutine = null; }
            if (bgmFadeRoutine != null) { StopCoroutine(bgmFadeRoutine); bgmFadeRoutine = null; }
            if (bgmSource != null && bgmSource.isPlaying) bgmSource.Stop();
        }

        /// <summary>
        /// 战斗 BGM 起播：**由 BOSS 触发 noticePlayer 时调用**（用户 2026-10-20 口径），
        /// 不是在「开始战斗」那一刻就播。带 bgmFadeDuration 秒淡入。
        /// </summary>
        public void StartBattleBgm()
        {
            if (bgmSource == null || bgmBattle == null) return;
            bgmSource.volume = 0f;
            StartBgmRoutine();
            if (bgmFadeRoutine != null) StopCoroutine(bgmFadeRoutine);
            bgmFadeRoutine = StartCoroutine(BgmFadeInRoutine());
        }

        private System.Collections.IEnumerator BgmFadeInRoutine()
        {
            float d = Mathf.Max(0.01f, bgmFadeDuration);
            float t = 0f;
            while (t < d)
            {
                t += Time.unscaledDeltaTime;
                if (bgmSource != null) bgmSource.volume = bgmVolume * Mathf.Clamp01(t / d);
                yield return null;
            }
            if (bgmSource != null) bgmSource.volume = bgmVolume;
            bgmFadeRoutine = null;
        }

        /// <summary>启动 BGM 协程：播一遍 → 等 bgmRepeatGap 秒 → 再播（用户口径 2s，不是无缝 loop）。</summary>
        private void StartBgmRoutine()
        {
            if (bgmSource == null || bgmBattle == null) return;
            if (bgmRoutine != null) StopCoroutine(bgmRoutine);
            bgmSource.clip = bgmBattle;
            bgmRoutine = StartCoroutine(BgmRepeatRoutine());
        }

        private System.Collections.IEnumerator BgmRepeatRoutine()
        {
            while (true)
            {
                if (bgmSource == null || bgmBattle == null) { bgmRoutine = null; yield break; }
                if (bgmSource.clip != bgmBattle) bgmSource.clip = bgmBattle;
                bgmSource.loop = false;
                bgmSource.Play();

                // 用 unscaled 计时等它自然播完：timeScale=0（菜单）与卡肉顿帧都不影响音乐时长
                float len = Mathf.Max(0.1f, bgmBattle.length);
                float t = 0f;
                while (t < len) { t += Time.unscaledDeltaTime; yield return null; }
                bgmSource.Stop();

                if (bgmRepeatGap > 0.01f) yield return new WaitForSecondsRealtime(bgmRepeatGap);
            }
        }

        /// <summary>启动环境音循环（双路交叉淡入）。重复调用会重开。</summary>
        private void StartAmbientRoutine()
        {
            if (ambientA == null || ambientB == null || ambientRain == null) return;
            if (ambientRoutine != null) StopCoroutine(ambientRoutine);
            ambientRoutine = StartCoroutine(AmbientLoopRoutine());
        }

        /// <summary>
        /// 环境音循环：播到「结束前 ambientCrossfade 秒」时开出第二路并做等功率交叉淡入，
        /// 结束后两路角色互换。这样接缝处始终是一个在淡出、一个在淡入，不会有「啪」的断点。
        /// 用户口径：结束前 1s 进入下一循环。
        /// </summary>
        private System.Collections.IEnumerator AmbientLoopRoutine()
        {
            AudioSource cur = ambientA;
            AudioSource nxt = ambientB;
            float len = Mathf.Max(0.1f, ambientRain.length);
            float xf = Mathf.Clamp(ambientCrossfade, 0.05f, len * 0.5f);
            float xfStart = Mathf.Max(0.05f, len - xf);

            nxt.Stop();
            cur.clip = ambientRain;
            cur.time = 0f;
            cur.volume = 0f;
            cur.Play();

            while (true)
            {
                if (ambientRain == null) { ambientRoutine = null; yield break; }
                if (cur.clip != ambientRain) cur.clip = ambientRain;

                // ① 正常播放，直到接近结尾
                while (cur.isPlaying && cur.time < xfStart)
                {
                    cur.volume = ambientVolume * ambientMaster * ultAmbientScale;
                    yield return null;
                }

                // ② 交叉淡入：另一路从 0 起播，等功率曲线（cos/sin）避免中间塌陷
                nxt.clip = ambientRain;
                nxt.time = 0f;
                nxt.volume = 0f;
                nxt.Play();
                float t = 0f;
                while (t < xf)
                {
                    t += Time.unscaledDeltaTime;
                    float k = Mathf.Clamp01(t / xf);
                    float w1 = Mathf.Cos(k * Mathf.PI * 0.5f);
                    float w2 = Mathf.Sin(k * Mathf.PI * 0.5f);
                    cur.volume = ambientVolume * ambientMaster * ultAmbientScale * w1;
                    nxt.volume = ambientVolume * ambientMaster * ultAmbientScale * w2;
                    yield return null;
                }

                // ③ 旧的一路收掉，角色互换
                cur.Stop();
                cur.volume = 0f;
                AudioSource tmp = cur; cur = nxt; nxt = tmp;
            }
        }

        private System.Collections.IEnumerator FadeInAudioRoutine()
        {
            float d = Mathf.Max(0.01f, startFadeDuration);
            float t = 0f;
            while (t < d)
            {
                t += Time.unscaledDeltaTime;
                float k = Mathf.Clamp01(t / d);
                ambientMaster = k;                       // 环境音两路的音量由 AmbientLoopRoutine 每帧乘这个值
                yield return null;
            }
            ambientMaster = 1f;
            fadeRoutine = null;
        }

        // ===================== 内部 =====================

        private void Play(AudioClip clip, float volume, float pitch, string cue, bool throttle)
        {
            if (clip == null || voices == null || voices.Length == 0) return;
            if (throttle)
            {
                float last;
                if (lastCueTime.TryGetValue(cue, out last) && Time.unscaledTime - last < minRetriggerInterval) return;
                lastCueTime[cue] = Time.unscaledTime;
            }
            lastCue = cue;

            var src = voices[voiceCursor];
            voiceCursor = (voiceCursor + 1) % voices.Length;
            src.Stop();
            src.clip = clip;
            src.pitch = Mathf.Clamp(pitch, 0.5f, 2f);
            src.volume = Mathf.Clamp01(volume) * Mathf.Clamp01(sfxVolume);
            src.Play();

            if (debugLogAudio) Debug.Log("[AudioManager] " + cue + " vol=" + src.volume.ToString("0.00") + " pitch=" + src.pitch.ToString("0.00"));
        }
    }
}
