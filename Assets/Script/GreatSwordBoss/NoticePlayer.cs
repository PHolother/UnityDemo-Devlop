using UnityEngine;
using UnityEngine.Events;

public class NoticePlayer : MonoBehaviour
{
    private Animator animator;
    private Transform player;

    private bool inBattle;
    private bool isTurning;
    
    private float turnStartTime;
    private float turnSpeed = 9f;
    private float turnTimeDuration = 0.5f;

    private int noticePlayerHash;

    [Header("警惕距离")]
    [Tooltip("玩家进入此水平距离（米）触发 BOSS 进战（拔刀/转向/战斗 BGM）。\n" +
             "2026-10-23 用户口径：25（原 30）。配置位置：GreatSword Boss → NoticePlayer")]
    [SerializeField] private float noticeDistance = 25f;

    [Header("战斗事件")]
    [Tooltip("进入战斗时触发")]
    private UnityEvent onBattleStart = new UnityEvent();
    public UnityEvent OnBattleStart => onBattleStart;
    void Start()
    {
        animator = GetComponent<Animator>();
        player = GameObject.FindGameObjectWithTag("Player").transform;
        
        noticePlayerHash = Animator.StringToHash("noticePlayer");
    }

    // Update is called once per frame
    void Update()
    {
        CheckDistanceBetweenPlayer();
        UpdateTimer();
    }

    private void CheckDistanceBetweenPlayer()
    {
        if (inBattle) return;
        
        var distance = Vector3.Distance(transform.position, player.position);
        if (distance > noticeDistance) return;
        
        inBattle = true;
        animator.SetTrigger(noticePlayerHash);
        
        // 触发战斗开始事件
        onBattleStart.Invoke();
        BattleLog.RoundStart("boss_notice dist=" + distance.ToString("0.0"));   // 探针：一局开始 = 素材时间轴 t=0

        // 战斗 BGM：BOSS「发现玩家」这一刻才起播（用户 2026-10-20 口径）
        // —— 不再是「点开始战斗」就播，而是 BOSS 进战（EquipAndTurnToPlayer）时才响
        var battleAudio = Script.Audio.AudioManager.Get();
        if (battleAudio != null) battleAudio.StartBattleBgm();

        Debug.Log("[NoticePlayer] 战斗开始事件已触发");
    }
    
    private void TurnToPlayer()
    {
        var direction = (player.position - transform.position).normalized;
        direction.y = 0;
        transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.LookRotation(direction), turnSpeed * Time.deltaTime);
    }

    public void StimulateTimer()
    {
        isTurning = true;
        turnStartTime = Time.time;
    }
    
    private void UpdateTimer()
    {
        if (!isTurning) return;
        if (Time.time - turnStartTime > turnTimeDuration) isTurning = false;
        TurnToPlayer();
    }
}
