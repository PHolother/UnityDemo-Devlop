using UnityEngine;

namespace Script.Base.Interface.Battle
{
    /// <summary>
    /// 伤害免疫接口：由拥有「状态性无敌」的角色实现（受击 i-frame、演出无敌等）。
    /// <see cref="Script.Base.BattleAttribute.Health"/> 在扣血前逐个询问父链上的实现，
    /// 任一返回 true 即整次伤害被忽略 —— 不扣血、不发 OnHealthChanged、不发 OnHurtReaction。
    /// 与 <see cref="IDamageDefender"/> 的分工：
    ///   · Defender = 主动防御（举盾/格挡），有防御成功的表现与消费事件；
    ///   · Immune   = 状态无敌（受击后 0.8s 等），命中应当完全没有结算。
    /// 两者都在扣血前判定，互不覆盖。
    /// </summary>
    public interface IDamageImmune
    {
        /// <summary>
        /// 当前是否免疫本次伤害。
        /// </summary>
        /// <param name="damage">即将结算的伤害值（供「只免疫某类伤害」的扩展实现使用）</param>
        /// <returns>true=整次伤害忽略；false=正常结算</returns>
        bool IsDamageImmune(int damage);
    }
}
