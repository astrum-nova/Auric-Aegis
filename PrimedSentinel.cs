using System;
using BepInEx;
using HarmonyLib;
using HutongGames.PlayMaker;
using System.Collections;
using System.Linq;
using TeamCherry.Localization;
using UnityEngine;
using HutongGames.PlayMaker.Actions;
using Silksong.FsmUtil;

//! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! 
//! using BepInEx.Logging;
//! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG !

namespace Silksong.Mods.PrimedSentinel;

[BepInDependency(FsmUtil.Plugin.Id)]
[BepInPlugin("com.astrumnova.auricaegis", "Auric Aegis", "0.0.1")]
[BepInProcess("Hollow Knight Silksong.exe")]
public class PrimedSentinel : BaseUnityPlugin
{
    private static int INITIAL_HP = 1800;
    private static int PHASE_2_THRESHOLD = 1500;
    private static int PARRY_DAMAGE = 2;
    private static int STUN_QUOTA = 100;
    private static int PARRY_SILK_GAIN_MULTIPLIER = 1;
    private static int stunCounter;             //? Counter for frames where player has parried, resets to 0 when reaches 100
    private static GameObject gameObj;          //? Reference to the main game object
    public static PlayMakerFSM control;         //? Reference to the boss control fsm
    private static HealthManager healthManager; //? Reference to the health manager of the boss
    private static bool enable;                 //? Bool used to determine wether to run the boss logic
    private static bool phase2;                 //? Bool used to determines wether to do phase 2 follow ups or not
    private static bool risingSlashedOnce;      //? Bool used for the phase 2 rising slash follow up
    private static bool diveFollowUpSelected;   //? Bool used to fix a bug where another dive follow up would be queued while another was being executed already
    private static bool risingSlashing;         //? Bool used to know when the boss is performing the rising slash to avoid some bugs
    private static bool windSlashedOnce;        //? Bool used for the phase 2 windslash follow up
    private static bool dashStabbedOnce = true; //? Bool used for the phase 2 double dash stab
    private static bool isCrossStitching;       //? Bool used to know when to disable parry chip damage since hero.isParrying() counts cross stitch aswell (tc why) 
    
    //? States where boss invincibility should the activated
    private static readonly string[] stunStates = { "Stun Start", "Stun Air", "Stun Land", "Stunned", "Stun Damage" };
    
    //! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG !
    //! private static readonly ManualLogSource logger = BepInEx.Logging.Logger.CreateLogSource("Auric Aegis");
    //! public static void log(string msg) => logger.LogInfo(msg);
    //! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG ! DEBUG !
    
    private void Awake()
    {
        INITIAL_HP = Config.Bind(
            "Boss Settings",
            "Initial HP",
            1800,
            "The total HP the boss starts with at the beginning of the fight."
        ).Value;
        PHASE_2_THRESHOLD = Config.Bind(
            "Boss Settings",
            "Phase 2 Threshold",
            1500,
            "When HP drops to this value, the next stun will trigger Phase 2."
        ).Value;
        PARRY_DAMAGE = Config.Bind(
            "Boss Settings",
            "Parry Damage",
            2,
            "Amount of damage dealt to the boss each frame the player parries."
        ).Value;
        STUN_QUOTA = Config.Bind(
            "Boss Settings",
            "Stun Quota",
            100,
            "How many parried frames are required to stun the boss."
        ).Value;
        PARRY_SILK_GAIN_MULTIPLIER = Config.Bind(
            "Boss Settings",
            "Parry Silk Gain Multiplier",
            1,
            "Multiplier for parry silk gain, by default it does nothing since its set to 1."
        ).Value; 
        Harmony.CreateAndPatchAll(typeof(PrimedSentinel));
        Harmony.CreateAndPatchAll(typeof(Patch_SpawnObjectFromGlobalPool_OnEnter));
        StartCoroutine(WaitAndPatch());
        Logger.LogInfo("com.astrumnova.auricaegis loaded and initialized!");
    }
    
    [HarmonyPostfix]
    [HarmonyPatch(typeof(PlayMakerFSM), "OnEnable")]
    private static void OnFsmEnabled(PlayMakerFSM __instance)
    {
        if (control == null &&
            __instance.FsmName == "Control" &&
            __instance.gameObject.scene.name == "Hang_17b" &&
            __instance.FsmStates.FirstOrDefault(state => state.Name == "First Idle") != null)
        {
            PlayerData.instance.encounteredSongChevalierBoss = true;
            enable = true;
            control = __instance;
            gameObj = __instance.gameObject;
            healthManager = gameObj.GetComponent<HealthManager>();
            healthManager.hp = INITIAL_HP;
            
            //* REMOVE IDLE STATES SO HE ALWAYS ATTACKS IF POSSIBLE
            removeEventFromState("Target Check",          "NEEDOLIN");
            removeEventFromState("Rising Slash Followup", "FALL");
            removeEventFromState("Rising Slash Followup", "STEP");
            removeEventFromState("WJ Cross Slash",        "CANCEL");
            removeEventFromState("Jump Rise",             "LAND");
            
            //* ATTACK SPEED VALUES
            control.GetFirstActionOfType<SetVelocityByScale>("Rising Slash").speed = -60f;
            control.GetFirstActionOfType<SetVelocityAsAngle>("Dive").speed = 120f;
            control.GetFirstActionOfType<SetVelocityByScale>("DashStab Dash").speed = -100f;
            control.GetFirstActionOfType<SetFloatValue>("Windslash G").floatValue = -70f;
            control.GetFirstActionOfType<SetVelocity2d>("Windslash G").y = 40f;
            control.GetFirstActionOfType<SetFloatValue>("Windslash A").floatValue = -70f;
            control.GetLastActionOfType<SetFloatValue>("Windslash A").floatValue = -40f;
            control.GetLastActionOfType<SetVelocityByScale>("CrossSlash Recoil").speed = 15f;
                
            //* TELEGRAPHY (MOST OF THE TELEGRAPHY IS HANDLED IN THE HUGE SWITCH STATEMENT BELOW)
            control.GetFirstActionOfType<Wait>("Idle").time = -1f;
            control.GetFirstActionOfType<ConvertBoolToFloat>("Idle").floatVariable = 0f;
            control.GetFirstActionOfType<ConvertBoolToFloat>("Idle").falseValue = 0f;
            control.GetLastActionOfType<FaceObjectV2>("Dive Dir").pauseBetweenTurns = 0f;
            control.GetLastActionOfType<Wait>("CS Antic").time = 0.25f;
        }
    }
    
    [HarmonyPostfix]
    [HarmonyPatch(typeof(FsmState), "OnEnter")]
    private static void OnFSMStateEntered(FsmState __instance)
    {
        if (control == null)
        {
            enable = false; 
            return;
        }
        
        //? Main switch handling telegraphy and follow ups
        switch (__instance.Name)
        {
            //? Starting setup
            case "Battle Start":
                stunCounter = 0;
                phase2 = false;              
                risingSlashedOnce = false;             
                diveFollowUpSelected = false;
                risingSlashing = false;      
                windSlashedOnce = false;     
                dashStabbedOnce = true;      
                isCrossStitching = false;    
                healthManager.IsInvincible = true;
                break;
            //? I dont know why its handled like this but it has 2 states of recovery from a stagger, so to proof it we need both here
            case "Stun Recover":
            case "Damage Recover":
                stunCounter = 0;
                if (healthManager.hp <= PHASE_2_THRESHOLD && !phase2)
                {
                    healthManager.hp = PHASE_2_THRESHOLD;
                    phase2 = true;
                    Destroy(gameObj.LocateMyFSM("Stun Control"));
                    control.SetState("Rising Slash Antic");
                }
                break;
            //? Rising slash
            case "Rising Slash Antic":
                risingSlashing = true;
                var startingX = control.transform.position.x;
                control.GetFirstActionOfType<SetVelocityByScale>("Rising Slash").speed = -60f;
                ChangeTelegraphy(__instance, "FINISHED", 0.6f);
                if (phase2)
                {
                    control.GetFirstActionOfType<SetVelocityByScale>("Rising Slash").ySpeed = 13.70306f;
                    control.StartCoroutine(FixRisingSlash(1.39f, startingX));
                    ChangeTelegraphy(__instance, "FINISHED", 1.4f);
                } else control.GetFirstActionOfType<SetVelocityByScale>("Rising Slash").ySpeed = HeroController.instance.transform.position.y * 3f;
                break;
            case "Rising Slash Followup":
                if (phase2)
                {
                    if (!risingSlashedOnce)
                    {
                        risingSlashedOnce = true;
                        control.SetState("Near Air Attack");
                    }
                    else
                    {
                        risingSlashedOnce = false;
                        control.SetState("Far Air Attack");
                    }
                }
                break;
            //? Dive
            case "Dive Antic":
                ChangeTelegraphy(__instance, "FINISHED", 0.3f);
                control.StartCoroutine(diveTurnAround(control.transform.position.x));
                break;
            case "Dive Land":
                if (phase2 && !diveFollowUpSelected)
                {
                    diveFollowUpSelected  = true;
                    string[] diveLandOptions = { "Rapid Slash Dash", "Dash Slash 1", "Windslash G" };
                    control.StartCoroutine(scheduleNextState(0.2f, diveLandOptions.GetRandomElement(), disableDiveFollowup:true));
                }
                if (risingSlashing) risingSlashing = false;
                break;
            //? Windslash
            case "WindSlash Type":
                control.GetLastActionOfType<SetFloatValue>("Windslash A").floatValue = -(60 - HeroController.instance.transform.position.y * 3);
                break;
            case "WindSlash Antic":
                if (control.transform.position.y < 7f) ChangeTelegraphy(__instance, "FINISHED", 0.4f);
                else if (phase2) ChangeTelegraphy(__instance, "FINISHED", 0.6f);
                break;
            case "WindSlash":
                bool air = control.transform.position.y > 10f;
                if (phase2 && windSlashedOnce)
                {
                    windSlashedOnce = false;
                    control.StartCoroutine(scheduleNextState(0.2f, air ? "Dive Dir" : "DashStab Antic"));
                } else if (air && !windSlashedOnce) windSlashedOnce = true;
                break;
            //? Dashstab
            case "DashStab Antic":
                if (phase2)
                {
                    if (dashStabbedOnce)
                    {
                        ChangeTelegraphy(__instance, "FINISHED", 0.5f);
                        control.GetFirstActionOfType<SetVelocityByScale>("DashStab Dash").speed = -200f;
                    }
                    else
                    {
                        ChangeTelegraphy(__instance, "FINISHED", 0.1f);
                        control.GetFirstActionOfType<SetVelocityByScale>("DashStab Dash").speed = -150f;
                    }
                }
                else
                {
                    ChangeTelegraphy(__instance, "FINISHED", 0.5f);
                }
                break;
            case "DashStab Dash":
                ChangeTelegraphy(__instance, "FINISHED", phase2 ? 0.02f : 0.05f);
                break;
            case "Stab 1":
                if (phase2)
                {
                    control.StartCoroutine(delayedTurnAround(0.15f));
                    if (dashStabbedOnce)
                    {
                        control.StartCoroutine(scheduleNextState(0.2f, "DashStab Antic"));
                        dashStabbedOnce = false;
                    }
                    else dashStabbedOnce = true;
                }
                break;
            //? Cross slash
            case "CrossSlash Recoil":
                string[] crossSlashOptions = { "Dive Dir", "Windslash A" };
                if (!risingSlashing) control.StartCoroutine(scheduleNextState(phase2 ? 0.2f : 0.1f, crossSlashOptions.GetRandomElement()));
                if (!phase2 && risingSlashing) risingSlashing = false;
                break;
            //? Hornet States
            case "Hornet Dead":
                if (control != null) deathReset();
                break;
            case "Parry Clash":
                isCrossStitching = true;
                if (phase2) healthManager.IsInvincible = true;
                control.StartCoroutine(disableInvincibility());
                break;
        }
    }
    
    public void FixedUpdate()
    {
        if (!enable) return;
        //? Fix bug where hornet coud get stuck out of bounds during the rising slash attack (thank you team cherry)
        if (risingSlashing)
        {
            var hornetPos = HeroController.instance.transform.position;
            if (hornetPos.x > 51.62) HeroController.instance.transform.position = new Vector3(51.610f, hornetPos.y, hornetPos.z);
            if (hornetPos.x < 27.51) HeroController.instance.transform.position = new Vector3(27.525f, hornetPos.y, hornetPos.z);
        }
        if (HeroController.instance.IsParrying() && !isCrossStitching && HeroController.instance.silkSpecialFSM.ActiveStateName != "Parry Stance")
        {
            if (stunCounter % 10 == 0 && stunCounter != 0) HeroController.instance.AddSilk(1 * PARRY_SILK_GAIN_MULTIPLIER, true);
            if (healthManager.hp > PARRY_DAMAGE) healthManager.hp -= PARRY_DAMAGE;
            else healthManager.hp = 1;
            stunCounter += PARRY_DAMAGE;
            if (stunCounter >= STUN_QUOTA) if (!phase2 && control.transform.position.y < 8 && !risingSlashing) control.SendEvent("STUN");
            healthManager.SpriteFlash.FlashEnemyHit();
        }
        //? Boss invincibility logic for phase 1, and then also resets the mod variables if the boss dies, so we can replay it with godhome
        if (!phase2)
        {
            if (stunStates.Contains(control.ActiveStateName) && healthManager.IsInvincible) healthManager.IsInvincible = false;
            else if (!stunStates.Contains(control.ActiveStateName) && !healthManager.IsInvincible) healthManager.IsInvincible = true;
        } else if (healthManager.hp <= 0) deathReset();
    }
    
    //* HELPER FUNCTIONS
    private static void ChangeTelegraphy(FsmState state, string eventName, float delay) => control.StartCoroutine(ForceNextState(state, eventName, delay));
    private static void removeEventFromState(string stateName, string eventName)
    {
        var state = control.FsmStates.FirstOrDefault(state => state.Name == stateName);
        state.Transitions = state.Transitions
            .Where(t => t.EventName != eventName)
            .ToArray();
    }
    private static void deathReset()
    {
        gameObj = null;                 
        enable = false;                 
        control = null;                 
        healthManager = null;           
        stunCounter = 0;                  
        phase2 = false;                 
        risingSlashedOnce = false;      
        diveFollowUpSelected = false;   
        risingSlashing = false;         
        windSlashedOnce = false;        
        dashStabbedOnce = true;         
        isCrossStitching = false;       
    }
    
    //* COROUTINES
    private static IEnumerator WaitAndPatch()
    {
        yield return new WaitForSeconds(2f); // Give game time to init Language
        Harmony.CreateAndPatchAll(typeof(Language_Get_Patch));
    }
    private static IEnumerator disableInvincibility()
    {
        yield return new WaitForSeconds(1.5f); 
        isCrossStitching = false;
        if (phase2) healthManager.IsInvincible = false; 
    }
    private static IEnumerator ForceNextState(FsmState state, string eventName, float delay)
    {
        yield return new WaitForSeconds(delay);

        var transition = state.Transitions.FirstOrDefault(t => t.EventName == eventName);

        if (transition != null) control.SetState(transition.ToState);
    }
    private static IEnumerator scheduleNextState(float delay, string state, bool disableDiveFollowup = false)
    {
        yield return new WaitForSeconds(delay);
        control.SetState(state);
        if (disableDiveFollowup) diveFollowUpSelected = false;
    }
    private static IEnumerator FixRisingSlash(float delay, float startingX)
    {
        yield return new WaitForSeconds(delay);

        var knightX = control.transform.position.x;
        var hornetX = HeroController.instance.transform.position.x;
        int sign = ( (knightX - hornetX) * (knightX - startingX) > 0 ) ? -1 : 1;
        control.GetFirstActionOfType<SetVelocityByScale>("Rising Slash").speed = 60f * sign;
    }
    private static IEnumerator diveTurnAround(float startingX)
    {
        yield return new WaitForSeconds(0.5f);
            
        var knightX = control.transform.position.x;
        var hornetX = HeroController.instance.transform.position.x;
        if (knightX > startingX)
        {
            if (hornetX < knightX) control.transform.FlipLocalScale(x:true);
        }
        else
        {
            if (hornetX > knightX) control.transform.FlipLocalScale(x:true);
        }
    }
    private static IEnumerator delayedTurnAround(float delay)
    {
        yield return new WaitForSeconds(delay);
        control.transform.FlipLocalScale(x:true);
    }
}

[HarmonyPatch(typeof(SpawnObjectFromGlobalPool), nameof(SpawnObjectFromGlobalPool.OnEnter))]
public static class Patch_SpawnObjectFromGlobalPool_OnEnter
{
    private static readonly Vector3 CROSSSLASH = new (2.50f, 2.50f, 1.00f);
    private static readonly Vector3 PROJECTILE = new (2.25f, 2.20f, 1.00f);
    [HarmonyPostfix]
    static void Postfix(SpawnObjectFromGlobalPool __instance)
    {
        if (PrimedSentinel.control == null) return; //? Check if we are fighting the boss so we dont patch every projectile in the game
        if (__instance.storeObject.Value == null) return; //? On Battle Start for some reason this is null and throws a null ref exception
        var go = __instance.storeObject.Value.gameObject;
        if (go == null) return;
        var spawned = go.transform;
        if (spawned.name.StartsWith("Song Knight CrossSlash"))
        {
            spawned.localScale = CROSSSLASH;
            MakeProjectileRenderAboveWalls(__instance.storeObject.Value.gameObject);
        } else if (spawned.name.StartsWith("Song Knight Projectile"))
        {
            spawned.localScale = PROJECTILE;
            __instance.storeObject.Value.gameObject.GetComponent<Collider2D>().isTrigger = true;
            MakeProjectileIgnoreEnvironment(__instance.storeObject.Value.gameObject);
            RemoveProjectileWallEvents(__instance.storeObject.Value.gameObject);
            MakeProjectileRenderAboveWalls(__instance.storeObject.Value.gameObject);
        }
    }
    private static void MakeProjectileIgnoreEnvironment(GameObject projectile)
    {
        var colliders = projectile.GetComponentsInChildren<Collider2D>(true);
        if (colliders == null || colliders.Length == 0) return;
        foreach (var col in colliders)
        {
            int environmentLayer = LayerMask.NameToLayer("Terrain");
            if (environmentLayer >= 0) Physics2D.IgnoreLayerCollision(projectile.layer, environmentLayer, true);
            col.isTrigger = true;
        }
    }
    private static void MakeProjectileRenderAboveWalls(GameObject projectile)
    {
        var tk2dSprites = projectile.GetComponentsInChildren<tk2dSprite>(true);
        foreach (var s in tk2dSprites) s.SortingOrder = 1000;
    }
    private static void RemoveProjectileWallEvents(GameObject projectile)
    {
        var fsm = projectile.LocateMyFSM("Control");
        foreach (var state in fsm.FsmStates)
        {
            var newTransitions = state.Transitions
                .Where(t => !t.EventName.Equals("WALL", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (newTransitions.Length != state.Transitions.Length) state.Transitions = newTransitions;
        }
        foreach (var stateName in new[] { "Wall End", "Floor?" })
        {
            var s = fsm.GetState(stateName);
            if (s != null)
            {
                s.Transitions = Array.Empty<FsmTransition>();
                s.Actions = Array.Empty<FsmStateAction>();
            }
        }
    }
}

[HarmonyPatch(typeof(Language), "Get")]
[HarmonyPatch(new [] { typeof(string), typeof(string) })]
public static class Language_Get_Patch
{
    private static void Postfix(string key, string sheetTitle, ref string __result)
    {
        if (key == "SONG_KNIGHT_SUPER") __result = "The Last Sentinel";
        if (key == "SONG_KNIGHT_MAIN") __result = "Auric Aegis";
    }
}
