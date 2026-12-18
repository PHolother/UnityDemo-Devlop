using System.Collections.Generic;
using Script.Config;
using UnityEngine;

/// <summary>
/// BOSS 招式数据表：从 Config/BossConfig.xlsx 构建招式 / 条件 / 权重修正 / 阶段数据。
/// 表结构（xlsx 单文件多 Sheet）：
///   BossBase        基础属性：移动/控距/阻挡/失衡/血量（键值对）
///   BossAI          出招决策（键值对）——【已废弃】原权重序列槽位（槽位序列已删除，改为全局权重池）
///   BossSkills      组式技能表：SkillBase 默认值 + 每技能一组参数，子攻击（首列空）归属上一技能
///   BossConditions  条件定义（选项卡）
///   BossWeightMod   条件 → 权重修正（倍率/增量）——取代原 BossCooldown 的"减冷却"
///   BossPhase       阶段：条件 → 决策间隔 / 冷却倍率 / 目标距离 / 空档容忍 / 失衡序列
///   BossPhaseWeight 阶段 × 招式 的权重倍率
///
/// 决策口径（P1 大改后）：
///   权重 = 基础权重 × Σ(权重修正倍率) × Σ(阶段倍率) × 反复读惩罚
///   冷却 = 纯"防复读硬门"（不再是调参旋钮）；距离 = 每招自己的 [距离下限, 距离上限]
/// </summary>
public class BossSkillTable
{
    /// <summary>招式定义</summary>
    public class SkillDef
    {
        public string id;          // 招式ID（决策/调试用）
        public string name;        // 显示名
        public float minDist;      // 距离下限（米）：低于此距离不可用
        public float maxDist;      // 距离上限（米）：高于此距离不可用
        public float cooldown;     // 冷却（防复读硬门，秒）
        public int weight;         // 基础权重（0=不参与）
        public float damageMultiplier = 1f; // 该招式伤害倍率（BossSkills「伤害倍率」，未配置=1）
        /// <summary>
        /// 伤害倍率只作用于这些动画状态（BossSkills「倍率招式」，逗号分隔的 Animator 状态名，如 FocusR_Attack02）。
        /// 空 = 本招式链全部吃倍率（旧行为，如 whirl 0.4 全程生效）。
        /// 用途：蓄力下砸（focus ×2）只在「下砸那一下」生效，蓄力连段其后的攻击恢复普通伤害。
        /// </summary>
        public List<string> multiplierStates = new List<string>();
        public float maxMove;      // 位移上限（<=0 表示未配置，用 SkillBase 默认）
        public bool hasMaxMove;    // 是否显式配置了位移上限
        // 回身斩子攻击参数（仅 spike 用）
        public bool hasTurnBack;
        public float tbBehindMaxDistance;
        public float tbExtraLungeDistance;
        public float tbLungeStartNormalized;
        public float tbLungeEndNormalized;
        // defense 防御专属参数
        public int defenseTriggerHits = 3;
        public float defenseResetTime = 5f;
        // 空中攻击剑刃参数（仅 airAttack01 / airAttack02 组使用，其余招式忽略）
        public float bladeSpeed = 22f;      // 剑刃速度（米/秒）
        public float bladeWidth = 1.5f;     // 剑刃宽度（= 刀气根缩放；1 约等于原 prefab 直径 1.75m）
        public int bladeDamage = 20;        // 剑刃伤害（命中玩家，默认 20）
        public int bladeChipDamage = 7;     // 格挡穿甲伤害（玩家格挡成功仍扣的血，默认 7；0=格挡免伤）
    }

    /// <summary>条件定义（可配置选项卡内容）</summary>
    public class ConditionDef
    {
        public string id;
        public string varName;     // playerHitStreak / bossHpRatio / playerHpRatio / playerDist
        public string op;          // >= / <= / > / < / ==
    }

    /// <summary>权重修正规则：条件成立时把该招式权重 ×mul +add</summary>
    public class WeightModRule
    {
        public string skillId;
        public string conditionId;
        public float threshold;
        public float mul = 1f;
        public float add;
    }

    /// <summary>阶段定义：第一个条件成立者生效（表内顺序即优先级）</summary>
    public class PhaseDef
    {
        public string id;
        public string conditionId;
        public float threshold;
        public float tickInterval = 0.2f;     // 决策间隔（秒）
        public float cooldownScale = 1f;      // 出招冷却倍率
        public float desiredDistance = 3.4f;  // 该阶段的目标战斗距离（米）
        public float fallbackDelay = 3f;      // 该阶段的空档容忍（秒）
        public bool hasImbalanceSequence;
        public List<string> imbalanceSequence = new List<string>();
    }

    /// <summary>阶段 × 招式 权重倍率</summary>
    public class PhaseWeightRule
    {
        public string phaseId;
        public string skillId;
        public float mul = 1f;
    }

    /// <summary>条件求值上下文（当前帧的战场事实）</summary>
    public struct EvalContext
    {
        public int playerHitStreak;
        public float bossHpRatio;
        public float playerHpRatio;
        public float playerDist;
    }

    public Dictionary<string, SkillDef> skills = new Dictionary<string, SkillDef>();
    public Dictionary<string, ConditionDef> conditions = new Dictionary<string, ConditionDef>();
    public List<WeightModRule> weightMods = new List<WeightModRule>();
    public List<PhaseDef> phases = new List<PhaseDef>();
    public List<PhaseWeightRule> phaseWeights = new List<PhaseWeightRule>();

    // SkillBase 默认值
    public float skillDefaultMaxMove = 4f;
    public float skillDefaultCooldown = 5f;

    // 行为开关（BossAI Sheet 决策键值区）
    public bool openingSpike;                 // 开局必突刺（只一次）
    public string fallbackSkill = "defense";  // 权重池为空时的最后兜底招式
    public float fallbackDelay = 3f;          // 空档兜底延迟（秒，可被阶段覆盖）
    // 失衡轮换（键缺失默认）。2026-10-18：去 whirl——用户口径「失衡后禁止钢铁旋风」，
    // 表里的实际值也同步成同一条；这里的默认值只是"表读不到"时的兜底，同样不能再回落到旋风。
    public List<string> imbalanceSequence = new List<string> { "spike", "focus" };

    /// <summary>读取全部 Sheet。</summary>
    public void LoadAll()
    {
        LoadSkills();
        LoadConditions();
        LoadWeightMods();
        LoadPhases();
        LoadPhaseWeights();
        LoadDecisionFlags();
    }

    // ===================== 条件求值（BossWeightMod / BossPhase 共用） =====================

    public static float GetVarValue(string varName, EvalContext c)
    {
        switch (varName)
        {
            case "playerHitStreak": return c.playerHitStreak;
            case "bossHpRatio": return c.bossHpRatio;
            case "playerHpRatio": return c.playerHpRatio;
            case "playerDist": return c.playerDist;
            default: return 0f;
        }
    }

    /// <summary>条件是否成立。未定义的条件ID → false（并只警告一次，避免刷屏）。</summary>
    public bool EvalCondition(string conditionId, float threshold, EvalContext c)
    {
        if (string.IsNullOrEmpty(conditionId)) return false;
        if (!conditions.TryGetValue(conditionId, out var cond))
        {
            WarnUnknownCondition(conditionId);
            return false;
        }
        float v = GetVarValue(cond.varName, c);
        switch (cond.op)
        {
            case ">=": return v >= threshold;
            case "<=": return v <= threshold;
            case ">": return v > threshold;
            case "<": return v < threshold;
            case "==": return Mathf.Abs(v - threshold) < 0.0001f;
            default: return false;
        }
    }

    private readonly HashSet<string> warnedConditions = new HashSet<string>();
    private void WarnUnknownCondition(string id)
    {
        if (warnedConditions.Add(id))
            Debug.LogWarning("[BossSkillTable] 条件ID 未在 BossConditions 中定义：" + id + "（该规则永久不成立）");
    }

    /// <summary>招式当前距离档位是否放行。</summary>
    public static bool DistanceMatches(SkillDef def, float dist)
    {
        return def != null && dist >= def.minDist && dist <= def.maxDist;
    }

    // ===================== 解析 =====================

    private void LoadSkills()
    {
        skills.Clear();
        var (header, rows) = XlsxConfigLoader.LoadRows("BossConfig.xlsx", "BossSkills");
        if (header == null) { Debug.LogWarning("[BossSkillTable] BossSkills Sheet 不存在或为空"); return; }
        int cId = XlsxConfigLoader.ColumnIndex(header, "招式ID");
        int cName = XlsxConfigLoader.ColumnIndex(header, "参数名");
        int cVal = XlsxConfigLoader.ColumnIndex(header, "值");

        SkillDef current = null;
        foreach (var row in rows)
        {
            string id = XlsxConfigLoader.Cell(row, cId);
            string param = XlsxConfigLoader.Cell(row, cName);
            string val = XlsxConfigLoader.Cell(row, cVal);
            if (param.Length == 0) continue;

            // 首列非空 = 新技能/分组；同一技能后续行（首列重复）复用已有实例
            if (id.Length > 0)
            {
                if (id == "SkillBase") current = null;
                else if (skills.TryGetValue(id, out var existing)) current = existing;
                else { current = new SkillDef { id = id, name = id, minDist = 0f, maxDist = 99f }; skills[id] = current; }
            }

            if (id == "SkillBase")
            {
                if (param == "默认位移上限") skillDefaultMaxMove = ParseFloat(val, 4f);
                else if (param == "默认冷却") skillDefaultCooldown = ParseFloat(val, 5f);
                continue;
            }
            if (current == null) continue;

            switch (param)
            {
                case "距离下限": current.minDist = ParseFloat(val, 0f); break;
                case "距离上限": current.maxDist = ParseFloat(val, 99f); break;
                case "冷却": current.cooldown = ParseFloat(val, skillDefaultCooldown); break;
                case "权重": current.weight = ParseInt(val, 10); break;
                case "伤害倍率": current.damageMultiplier = ParseFloat(val, 1f); break;
                case "倍率招式":
                    // 逗号分隔的动画状态名：伤害倍率只在进入这些状态时生效，其余状态归一为 1
                    current.multiplierStates.Clear();
                    foreach (var part in val.Split(','))
                    {
                        string s = part.Trim();
                        if (s.Length > 0) current.multiplierStates.Add(s);
                    }
                    break;
                case "位移上限":
                    if (val.Length > 0) { current.maxMove = ParseFloat(val, 4f); current.hasMaxMove = true; }
                    else current.hasMaxMove = false;
                    break;
                case "回身斩判定距离": current.hasTurnBack = true; current.tbBehindMaxDistance = ParseFloat(val, 4f); break;
                case "回身斩附加前冲": current.tbExtraLungeDistance = ParseFloat(val, 0.8f); break;
                case "回身斩前冲起始": current.tbLungeStartNormalized = ParseFloat(val, 0.5086f); break;
                case "回身斩前冲结束": current.tbLungeEndNormalized = ParseFloat(val, 0.8389f); break;
                case "被打次数触发防御": current.defenseTriggerHits = ParseInt(val, 3); break;
                case "惩罚重置时间": current.defenseResetTime = ParseFloat(val, 5f); break;
                // 空中攻击剑刃参数（airAttack01 / airAttack02 组）
                case "剑刃速度": current.bladeSpeed = ParseFloat(val, 22f); break;
                case "剑刃宽度": current.bladeWidth = ParseFloat(val, 1.5f); break;
                case "剑刃伤害": current.bladeDamage = ParseInt(val, 20); break;
                case "格挡穿甲伤害": current.bladeChipDamage = ParseInt(val, 7); break;
                default:
                    Debug.LogWarning("[BossSkillTable] BossSkills 未知参数名（已忽略）：" + param);
                    break;
            }
        }

        foreach (var kv in skills)
        {
            if (!kv.Value.hasMaxMove) kv.Value.maxMove = skillDefaultMaxMove;
            if (kv.Value.cooldown <= 0f) kv.Value.cooldown = skillDefaultCooldown;
            if (kv.Value.maxDist < kv.Value.minDist) kv.Value.maxDist = kv.Value.minDist;
        }
        Debug.Log("[BossSkillTable] 已加载 " + skills.Count + " 个招式（距离档/权重/冷却/伤害倍率）");
        // 伤害倍率只打印非 1 的招式：改表后看这一行就能确认「伤害倍率」是否被读到
        foreach (var kv in skills)
        {
            if (Mathf.Abs(kv.Value.damageMultiplier - 1f) > 0.0001f)
                Debug.Log("[BossSkillTable] 招式伤害倍率 " + kv.Key + " = ×" + kv.Value.damageMultiplier.ToString("0.###")
                    + (kv.Value.multiplierStates.Count > 0
                        ? "（只作用于状态：" + string.Join(",", kv.Value.multiplierStates) + "，其余状态=×1）"
                        : "（整条招式链生效）"));
        }
    }

    private void LoadConditions()
    {
        conditions.Clear();
        var (header, rows) = XlsxConfigLoader.LoadRows("BossConfig.xlsx", "BossConditions");
        if (header == null) { Debug.LogWarning("[BossSkillTable] BossConditions Sheet 不存在或为空"); return; }
        int cId = XlsxConfigLoader.ColumnIndex(header, "条件ID");
        int cVar = XlsxConfigLoader.ColumnIndex(header, "比较变量");
        int cOp = XlsxConfigLoader.ColumnIndex(header, "比较方式");
        foreach (var row in rows)
        {
            string id = XlsxConfigLoader.Cell(row, cId);
            if (id.Length == 0) continue;
            conditions[id] = new ConditionDef
            {
                id = id,
                varName = XlsxConfigLoader.Cell(row, cVar),
                op = XlsxConfigLoader.Cell(row, cOp),
            };
        }
    }

    /// <summary>BossWeightMod：招式ID | 条件ID | 条件阈值 | 权重倍率 | 权重增量</summary>
    private void LoadWeightMods()
    {
        weightMods.Clear();
        var (header, rows) = XlsxConfigLoader.LoadRows("BossConfig.xlsx", "BossWeightMod");
        if (header == null) { Debug.LogWarning("[BossSkillTable] BossWeightMod Sheet 不存在（权重修正不可用）"); return; }
        int cSkill = XlsxConfigLoader.ColumnIndex(header, "招式ID");
        int cCond = XlsxConfigLoader.ColumnIndex(header, "条件ID");
        int cThr = XlsxConfigLoader.ColumnIndex(header, "条件阈值");
        int cMul = XlsxConfigLoader.ColumnIndex(header, "权重倍率");
        int cAdd = XlsxConfigLoader.ColumnIndex(header, "权重增量");
        foreach (var row in rows)
        {
            string sid = XlsxConfigLoader.Cell(row, cSkill);
            string cid = XlsxConfigLoader.Cell(row, cCond);
            if (sid.Length == 0 || cid.Length == 0) continue;
            weightMods.Add(new WeightModRule
            {
                skillId = sid,
                conditionId = cid,
                threshold = ParseFloat(XlsxConfigLoader.Cell(row, cThr), 0f),
                mul = cMul >= 0 ? ParseFloat(XlsxConfigLoader.Cell(row, cMul), 1f) : 1f,
                add = cAdd >= 0 ? ParseFloat(XlsxConfigLoader.Cell(row, cAdd), 0f) : 0f,
            });
        }
        Debug.Log("[BossSkillTable] BossWeightMod 规则 " + weightMods.Count + " 条");
    }

    /// <summary>BossPhase：阶段ID | 条件ID | 条件阈值 | 决策间隔 | 冷却倍率 | 目标距离 | 空档容忍 | 失衡序列</summary>
    private void LoadPhases()
    {
        phases.Clear();
        var (header, rows) = XlsxConfigLoader.LoadRows("BossConfig.xlsx", "BossPhase");
        if (header == null) { Debug.LogWarning("[BossSkillTable] BossPhase Sheet 不存在（按无阶段运行）"); return; }
        int cId = XlsxConfigLoader.ColumnIndex(header, "阶段ID");
        int cCond = XlsxConfigLoader.ColumnIndex(header, "条件ID");
        int cThr = XlsxConfigLoader.ColumnIndex(header, "条件阈值");
        int cTick = XlsxConfigLoader.ColumnIndex(header, "决策间隔");
        int cCd = XlsxConfigLoader.ColumnIndex(header, "冷却倍率");
        int cDist = XlsxConfigLoader.ColumnIndex(header, "目标距离");
        int cFb = XlsxConfigLoader.ColumnIndex(header, "空档容忍");
        int cSeq = XlsxConfigLoader.ColumnIndex(header, "失衡序列");
        foreach (var row in rows)
        {
            string pid = XlsxConfigLoader.Cell(row, cId);
            if (pid.Length == 0) continue;
            var p = new PhaseDef
            {
                id = pid,
                conditionId = XlsxConfigLoader.Cell(row, cCond),
                threshold = ParseFloat(XlsxConfigLoader.Cell(row, cThr), 0f),
                tickInterval = cTick >= 0 ? ParseFloat(XlsxConfigLoader.Cell(row, cTick), 0.2f) : 0.2f,
                cooldownScale = cCd >= 0 ? ParseFloat(XlsxConfigLoader.Cell(row, cCd), 1f) : 1f,
                desiredDistance = cDist >= 0 ? ParseFloat(XlsxConfigLoader.Cell(row, cDist), 3.4f) : 3.4f,
                fallbackDelay = cFb >= 0 ? ParseFloat(XlsxConfigLoader.Cell(row, cFb), 3f) : 3f,
            };
            string seq = cSeq >= 0 ? XlsxConfigLoader.Cell(row, cSeq) : "";
            if (seq.Length > 0)
            {
                p.hasImbalanceSequence = true;
                foreach (var part in seq.Split(','))
                {
                    string s = part.Trim();
                    if (s.Length > 0) p.imbalanceSequence.Add(s);
                }
            }
            phases.Add(p);
        }
        Debug.Log("[BossSkillTable] BossPhase 阶段 " + phases.Count + " 个");
    }

    /// <summary>BossPhaseWeight：阶段ID | 招式ID | 权重倍率</summary>
    private void LoadPhaseWeights()
    {
        phaseWeights.Clear();
        var (header, rows) = XlsxConfigLoader.LoadRows("BossConfig.xlsx", "BossPhaseWeight");
        if (header == null) { Debug.LogWarning("[BossSkillTable] BossPhaseWeight Sheet 不存在（阶段不改权重）"); return; }
        int cPhase = XlsxConfigLoader.ColumnIndex(header, "阶段ID");
        int cSkill = XlsxConfigLoader.ColumnIndex(header, "招式ID");
        int cMul = XlsxConfigLoader.ColumnIndex(header, "权重倍率");
        foreach (var row in rows)
        {
            string pid = XlsxConfigLoader.Cell(row, cPhase);
            string sid = XlsxConfigLoader.Cell(row, cSkill);
            if (pid.Length == 0 || sid.Length == 0) continue;
            phaseWeights.Add(new PhaseWeightRule
            {
                phaseId = pid,
                skillId = sid,
                mul = cMul >= 0 ? ParseFloat(XlsxConfigLoader.Cell(row, cMul), 1f) : 1f,
            });
        }
        Debug.Log("[BossSkillTable] BossPhaseWeight 规则 " + phaseWeights.Count + " 条");
    }

    /// <summary>
    /// 读 BossAI Sheet 的决策键值区（第一列=参数名, 第二列=值），提取行为开关。
    /// 首列是数字的行（历史的序列槽位）自动跳过。
    /// </summary>
    private void LoadDecisionFlags()
    {
        openingSpike = false;
        fallbackSkill = "defense";
        fallbackDelay = 3f;
        imbalanceSequence = new List<string> { "spike", "focus" };   // 2026-10-18 去 whirl（失衡期禁钢铁旋风）
        var (header, rows) = XlsxConfigLoader.LoadRows("BossConfig.xlsx", "BossAI");
        if (header == null) return;
        foreach (var row in rows)
        {
            if (row.Length < 2) continue;
            string k = row[0].Trim();
            if (k.Length == 0 || k.StartsWith("#")) continue;
            if (int.TryParse(k, out _)) continue;   // 历史槽位行
            string v = row[1].Trim();
            switch (k)
            {
                case "spikeAtFirstAttack":
                    openingSpike = v == "1" || v.ToLower() == "true";
                    break;
                case "fallbackSkill":
                    fallbackSkill = v;
                    break;
                case "fallbackDelay":
                    float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out fallbackDelay);
                    break;
                case "imbalanceSequence":
                    imbalanceSequence.Clear();
                    foreach (var part in v.Split(','))
                    {
                        string p = part.Trim();
                        if (p.Length > 0) imbalanceSequence.Add(p);
                    }
                    break;
            }
        }
    }

    private static float ParseFloat(string s, float fallback)
    {
        return float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : fallback;
    }

    private static int ParseInt(string s, int fallback)
    {
        return int.TryParse(s, out int i) ? i : fallback;
    }
}
