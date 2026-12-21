using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using AmongUs.GameOptions;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using InnerNet;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace MetaVibora;

[BepInPlugin("meta.vibora", "TudoMeta", "0.6.0")]
public class Plugin : BasePlugin
{
    internal const RoleTypes Viper = (RoleTypes)18;

    internal static Plugin Instance;
    internal static Harmony Harmony;
    internal static bool Armed;
    internal static float Duracao = 30f, Recarga = 20f;


    public override void Load()
    {
        Instance = this;
        Duracao = Config.Bind("Meta", "Duracao", 30f, "Segundos transformado").Value;
        Recarga = Config.Bind("Meta", "Recarga", 20f, "Segundos de espera").Value;

        Harmony = new Harmony("meta.vibora");
        // um por um: se um patch falhar, os outros continuam
        foreach (var type in typeof(Plugin).Assembly.GetTypes())
        {
            try { Harmony.CreateClassProcessor(type).Patch(); }
            catch (Exception e) { Log.LogError("Falha patch " + type.Name + ": " + e); }
        }

        // patches por nome (se o jogo mudar o nome, so avisa no log)
        PatchPC("Shapeshift", typeof(ShiftPatch), nameof(ShiftPatch.Postfix), true);
        PatchPC("CmdCheckShapeshift", typeof(CheckShiftPatch), nameof(CheckShiftPatch.Prefix), false);
        PatchPC("CheckShapeshift", typeof(CheckShiftPatch), nameof(CheckShiftPatch.Prefix), false);

        // regiao CriCri BR: tenta ja, e de novo quando o jogo carregar a lista de servidores
        CriCriRegion.Add();

        AddComponent<MetaButton>();
        Log.LogInfo("TudoMeta carregado!");
    }

    void PatchPC(string method, Type patchType, string patchMethod, bool postfix)
    {
        try
        {
            var orig = AccessTools.Method(typeof(PlayerControl), method);
            if (orig == null) { Log.LogWarning("Metodo nao achado: " + method); return; }
            var hm = new HarmonyMethod(patchType, patchMethod);
            if (postfix) Harmony.Patch(orig, postfix: hm);
            else Harmony.Patch(orig, prefix: hm);
        }
        catch (Exception e) { Log.LogError("Falha patch " + method + ": " + e); }
    }

}

// comandos do chat: /setrole, /TudoMeta, /LimitarFuncao, /LiberarFuncao
[HarmonyPatch(typeof(ChatController), nameof(ChatController.SendChat))]
static class ChatPatch
{
    static bool Prefix(ChatController __instance)
    {
        try
        {
            var area = __instance.freeChatField?.textArea;
            var p = (area?.text ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) return true;
            var cmd = p[0].ToLowerInvariant();
            if (cmd != "/setrole" && cmd != "/tudometa" && cmd != "/limitarfuncao" && cmd != "/liberarfuncao") return true;

            var arg = SetRole.Clean(p.Length > 1 ? p[1] : "");
            var reply = cmd == "/setrole" ? SetRole.Command(arg)
                : cmd == "/tudometa" ? TudoMeta.Toggle(arg)
                : TudoMeta.Limit(arg, cmd == "/limitarfuncao");
            area.SetText("", "");
            __instance.AddChat(PlayerControl.LocalPlayer, reply, true);
            return false;
        }
        catch (Exception e) { Plugin.Instance.Log.LogError(e); return true; }
    }
}

// segura os cargos do sorteio normal, TROCA o do host e so depois envia.
// assim o numero de impostores nunca muda e cada um recebe cargo uma vez so
static class SetRole
{
    internal static readonly Dictionary<string, RoleTypes> names = new()
    {
        { "tripulante", RoleTypes.Crewmate }, { "impostor", RoleTypes.Impostor },
        { "cientista", RoleTypes.Scientist }, { "engenheiro", RoleTypes.Engineer },
        { "metamorfo", RoleTypes.Shapeshifter }, { "barulhento", RoleTypes.Noisemaker },
        { "fantasma", RoleTypes.Phantom }, { "rastreador", RoleTypes.Tracker },
        { "detetive", RoleTypes.Detective }, { "vibora", Plugin.Viper },
        { "metavibora", Plugin.Viper },
    };

    // minusculo e sem acento: "Víbora" vira "vibora"
    internal static string Clean(string text)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var c in text.ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD))
            if (c < 128) sb.Append(c);
        return sb.ToString();
    }

    static RoleTypes? pending;
    static bool meta, selecting;
    static readonly Dictionary<byte, (PlayerControl p, RoleTypes role, bool over)> held = new();

    internal static string Command(string arg)
    {
        if (AmongUsClient.Instance == null || !AmongUsClient.Instance.AmHost) return "Só o host pode usar.";
        if (arg == "off") { pending = null; return "Desativado."; }
        if (!names.TryGetValue(arg, out var role)) return "Use: /setrole <cargo> ou /setrole off";
        pending = role;
        meta = arg == "metavibora";
        return "Cargo definido: " + arg + " (próxima partida)";
    }

    static bool Imp(RoleTypes r) => r == RoleTypes.Impostor || r == RoleTypes.Shapeshifter
        || r == RoleTypes.Phantom || r == Plugin.Viper;

    internal static void Begin()
    {
        held.Clear();
        Plugin.Armed = false;
        var client = AmongUsClient.Instance;
        selecting = pending.HasValue && client != null && client.AmHost
            && client.NetworkMode != NetworkModes.FreePlay
            && GameOptionsManager.Instance.CurrentGameOptions.GameMode == GameModes.Normal;
    }

    internal static bool Hold(PlayerControl p, RoleTypes role, bool over)
    {
        if (!selecting) return false;
        held[p.PlayerId] = (p, role, over);
        return true;
    }

    internal static void Finish()
    {
        if (!selecting) return;
        selecting = false;

        try { Swap(); }
        catch (Exception e) { Plugin.Instance.Log.LogError(e); }

        foreach (var h in held.Values)
        {
            try { h.p.RpcSetRole(h.role, h.over); }
            catch (Exception e) { Plugin.Instance.Log.LogError(e); }
        }
        held.Clear();
    }

    static void Swap()
    {
        var me = PlayerControl.LocalPlayer;
        if (!held.TryGetValue(me.PlayerId, out var mine)) return;
        var wanted = pending.Value;

        if (Imp(wanted) != Imp(mine.role))
        {
            byte? other = null;
            foreach (var kv in held)
                if (kv.Key != me.PlayerId && Imp(kv.Value.role) == Imp(wanted)) { other = kv.Key; break; }
            if (other == null) return; // sem com quem trocar: deixa o sorteio normal

            var o = held[other.Value];
            held[other.Value] = (o.p, Imp(wanted) ? RoleTypes.Crewmate : mine.role, o.over);
        }

        held[me.PlayerId] = (mine.p, wanted, mine.over);
        Plugin.Armed = meta;
        pending = null;
    }
}

[HarmonyPatch(typeof(RoleManager), nameof(RoleManager.SelectRoles))]
static class SelectPatch
{
    static void Prefix() => SetRole.Begin();
    // Finalizer roda mesmo se der erro, pra ninguem ficar sem cargo (tela preta)
    static void Finalizer() => SetRole.Finish();
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.RpcSetRole))]
static class SetRolePatch
{
    static bool Prefix(PlayerControl __instance, RoleTypes __0, bool __1) => !SetRole.Hold(__instance, __0, __1);
}

// o menu nativo do Metamorfo pede pro host checar; pro Meta-Viper o host libera
static class CheckShiftPatch
{
    public static bool Prefix(PlayerControl __instance, PlayerControl __0)
    {
        try
        {
            if (__instance == null || __0 == null || !Meta.Mine(__instance)) return true;
            __instance.RpcShapeshift(__0, true);
            return false;
        }
        catch (Exception e) { Meta.LogOnce(e); return true; }
    }
}

// qualquer metamorfose do jogador local atualiza o estado do botao
static class ShiftPatch
{
    public static void Postfix(PlayerControl __instance, PlayerControl __0)
    {
        try { Meta.OnShifted(__instance, __0); }
        catch (Exception e) { Meta.LogOnce(e); }
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.StartMeeting))]
static class MeetingPatch
{
    static void Prefix() => Meta.Revert(false);
}

[HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameEnd))]
static class EndPatch
{
    static void Postfix()
    {
        Plugin.Armed = false;
        Meta.Reset();
    }
}

// liga o meta em todas as funcoes do host, menos as limitadas
static class TudoMeta
{
    static bool on;
    static readonly HashSet<RoleTypes> limited = new();

    static bool IsHost => AmongUsClient.Instance != null && AmongUsClient.Instance.AmHost;

    internal static string Toggle(string arg)
    {
        if (!IsHost) return "Só o host pode usar.";
        if (arg != "on" && arg != "off") return "Use: /TudoMeta On ou /TudoMeta Off";
        on = arg == "on";
        if (!on) { Plugin.Armed = false; Meta.Revert(true); }
        return on ? "TudoMeta LIGADO" : "TudoMeta DESLIGADO";
    }

    internal static string Limit(string arg, bool block)
    {
        if (!IsHost) return "Só o host pode usar.";
        if (arg == "metavibora" || !Find(arg, out var role))
            return "Funções: tripulante, impostor, cientista, engenheiro, barulhento, fantasma, rastreador, detetive, vibora, anjo, influencer";
        if (role == RoleTypes.Shapeshifter) return "O Metamorfo já é meta de fábrica.";
        if (block) { limited.Add(role); Meta.Revert(true); }
        else limited.Remove(role);
        return arg + (block ? " sem Meta" : " liberado");
    }

    static bool Find(string arg, out RoleTypes role)
    {
        if (arg == "anjo") { role = RoleTypes.GuardianAngel; return true; }
        if (arg == "influencer" && Enum.TryParse("Influencer", true, out role)) return true;
        return SetRole.names.TryGetValue(arg, out role);
    }

    // morto vira "fantasma" do cargo: conta como o cargo de origem
    static RoleTypes Base(RoleTypes r) => r == RoleTypes.CrewmateGhost ? RoleTypes.Crewmate
        : r == RoleTypes.ImpostorGhost ? RoleTypes.Impostor : r;

    // essa funcao ganha o botao METAMORFAR?
    internal static bool Has(RoleTypes role)
    {
        role = Base(role);
        if (role == RoleTypes.Shapeshifter || limited.Contains(role)) return false;
        bool freeplay = AmongUsClient.Instance != null
            && AmongUsClient.Instance.NetworkMode == NetworkModes.FreePlay;
        return on || (role == Plugin.Viper && (Plugin.Armed || freeplay));
    }
}

static class Meta
{
    internal static bool Shifted, Menu;
    internal static float Until, ReadyAt;

    static AbilityButton btn;
    static string lastLabel;
    static bool logged;

    // controle de tamanho
    static PlayerControl scaleOwner;
    static float scaleSince, animUntil, nextScan;
    static readonly Dictionary<int, Vector3> baseScales = new();

    static bool Freeplay => AmongUsClient.Instance != null
        && AmongUsClient.Instance.NetworkMode == NetworkModes.FreePlay;

    internal static void Reset()
    {
        Shifted = Menu = false;
        Until = ReadyAt = animUntil = 0;
        baseScales.Clear();
        scaleOwner = null;
    }

    internal static void LogOnce(Exception e)
    {
        if (logged) return;
        logged = true;
        Plugin.Instance.Log.LogError(e);
    }

    internal static bool Mine(PlayerControl p)
    {
        var client = AmongUsClient.Instance;
        if (client == null || p == null || p != PlayerControl.LocalPlayer
            || p.Data == null || !TudoMeta.Has(p.Data.RoleType)) return false;
        return Freeplay || client.AmHost;
    }

    internal static bool CanUse()
    {
        var client = AmongUsClient.Instance;
        var me = PlayerControl.LocalPlayer;
        if (client == null || me == null || me.Data == null
            || MeetingHud.Instance != null || ExileController.Instance != null
            || Minigame.Instance != null) return false;

        if (!TudoMeta.Has(me.Data.RoleType)) return false;
        if (Freeplay) return true;

        return client.AmHost
            && client.GameState == InnerNetClient.GameStates.Started;
    }

    internal static void OnShifted(PlayerControl who, PlayerControl target)
    {
        if (who == null || who != PlayerControl.LocalPlayer || !who.AmOwner
            || who.Data == null || !TudoMeta.Has(who.Data.RoleType)) return;

        animUntil = Time.time + 1.6f;
        Menu = false;
        if (target != null && target != who)
        {
            if (!Shifted) { Shifted = true; Until = Time.time + Plugin.Duracao; }
        }
        else if (Shifted)
        {
            Shifted = false;
            ReadyAt = Time.time + Plugin.Recarga;
        }
    }

    internal static void Revert(bool animate)
    {
        Menu = false;
        if (!Shifted || PlayerControl.LocalPlayer == null) return;
        Shifted = false;
        ReadyAt = Time.time + Plugin.Recarga;
        animUntil = Time.time + 1.6f;
        try { PlayerControl.LocalPlayer.RpcShapeshift(PlayerControl.LocalPlayer, animate); }
        catch (Exception e) { Plugin.Instance.Log.LogError(e); }
    }

    // abre o mesmo menu verde do Metamorfo normal
    static bool OpenNative()
    {
        UnityEngine.Object spawned = null;
        try
        {
            var shifterType = AccessTools.TypeByName("ShapeshifterRole");
            if (shifterType == null || RoleManager.Instance == null) return false;

            var role = Traverse.Create(RoleManager.Instance).Method("GetRole", RoleTypes.Shapeshifter).GetValue();
            if (role == null) return false;

            var cast = role.GetType().GetMethod("TryCast");
            var shifter = cast?.MakeGenericMethod(shifterType).Invoke(role, null);
            if (shifter == null) return false;

            UnityEngine.Object prefab = null;
            foreach (var pr in shifterType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (pr.PropertyType.Name != "ShapeshifterMinigame") continue;
                prefab = pr.GetValue(shifter) as UnityEngine.Object;
                if (prefab != null) break;
            }
            if (prefab == null) return false;

            spawned = UnityEngine.Object.Instantiate(prefab);
            var mg = spawned.TryCast<Minigame>();
            if (mg == null) { UnityEngine.Object.Destroy(spawned); return false; }

            mg.transform.SetParent(Camera.main.transform, false);
            mg.transform.localPosition = new Vector3(0f, 0f, -50f);
            mg.Begin(null);
            return true;
        }
        catch (Exception e)
        {
            LogOnce(e);
            try { if (spawned != null) UnityEngine.Object.Destroy(spawned); } catch { }
            return false;
        }
    }

    static void OnClick()
    {
        try
        {
            if (!CanUse()) return;
            if (Shifted) { Revert(true); return; }
            if (ReadyAt - Time.time > 0) return;
            if (!OpenNative()) Menu = !Menu; // plano B: lista simples
        }
        catch (Exception e) { LogOnce(e); }
    }

    static void CreateButton(HudManager hud)
    {
        var template = hud.AbilityButton;
        btn = UnityEngine.Object.Instantiate(template, template.transform.parent);
        btn.name = "TudoMetaButton";

        var pb = btn.GetComponent<PassiveButton>();
        pb.OnClick = new UnityEngine.UI.Button.ButtonClickedEvent();
        pb.OnClick.AddListener((UnityEngine.Events.UnityAction)(Action)OnClick);

        // icone do Metamorfo (se falhar fica o do Acido)
        try
        {
            var role = Traverse.Create(RoleManager.Instance).Method("GetRole", RoleTypes.Shapeshifter).GetValue();
            var ab = role == null ? null : Traverse.Create(role).Property("Ability").GetValue();
            if (ab != null)
                AccessTools.Method(typeof(AbilityButton), "SetFromSettings").Invoke(btn, new object[] { ab });
        }
        catch { }

        lastLabel = null;
        btn.gameObject.SetActive(false);
    }

    static void Arrange()
    {
        try
        {
            var gt = AccessTools.TypeByName("GridArrange");
            var m = gt == null ? null : AccessTools.Method(gt, "ArrangeChilds");
            if (m == null) return;
            var t = btn.transform.parent;
            for (int i = 0; i < 3 && t != null; i++, t = t.parent)
            {
                var c = t.GetComponent(gt.Name);
                if (c != null) { m.Invoke(c, new object[m.GetParameters().Length]); return; }
            }
        }
        catch (Exception e) { LogOnce(e); }
    }

    internal static void Tick()
    {
        var me = PlayerControl.LocalPlayer;
        if (me == null || me.Data == null)
        {
            if (Shifted) Reset();
            if (btn != null) btn.gameObject.SetActive(false);
            return;
        }

        KeepScale(me);
        if (Shifted && (Time.time >= Until)) Revert(true);
        UpdateButton(me);
    }

    // a metamorfose deixava o boneco menor: guarda o tamanho de tudo e devolve o que encolher
    static void KeepScale(PlayerControl me)
    {
        if (!TudoMeta.Has(me.Data.RoleType) && !Shifted) { scaleOwner = null; return; }

        if (scaleOwner != me)
        {
            scaleOwner = me;
            scaleSince = Time.time;
            baseScales.Clear();
            nextScan = 0;
        }
        if (Time.time < animUntil || Time.time < scaleSince + 1.5f || Time.time < nextScan
            || me.Data.IsDead || me.inVent) return;
        nextScan = Time.time + 0.2f;

        var root = me.transform;
        foreach (var t in me.GetComponentsInChildren<Transform>(true))
        {
            int depth = 0;
            var p = t;
            while (p != null && p != root && depth < 5) { p = p.parent; depth++; }
            if (p != root || depth > 2) continue;

            int id = t.GetInstanceID();
            var s = t.localScale;
            if (!baseScales.TryGetValue(id, out var b))
            {
                baseScales[id] = new Vector3(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
                continue;
            }
            if (Mathf.Abs(s.x) < b.x - 0.002f || Mathf.Abs(s.y) < b.y - 0.002f || Mathf.Abs(s.z) < b.z - 0.002f)
                t.localScale = new Vector3(Mathf.Sign(s.x) * b.x, Mathf.Sign(s.y) * b.y, Mathf.Sign(s.z) * b.z);
        }
    }

    static void UpdateButton(PlayerControl me)
    {
        var hud = HudManager.Instance;
        if (hud == null || hud.AbilityButton == null) return;

        if (btn == null)
        {
            CreateButton(hud);
            if (btn == null) return;
        }

        bool show = CanUse();
        if (btn.gameObject.activeSelf != show)
        {
            btn.gameObject.SetActive(show);
            if (show) Arrange();
        }
        if (!show) { Menu = false; return; }

        string label;
        float t, max;
        if (Shifted) { label = "VOLTAR"; t = Until - Time.time; max = Plugin.Duracao; }
        else { label = "METAMORFAR"; t = ReadyAt - Time.time; max = Plugin.Recarga; }

        if (label != lastLabel) { btn.OverrideText(label); lastLabel = label; }
        btn.SetCoolDown(Mathf.Max(t, 0f), max);
    }

    // plano B: lista simples de jogadores
    internal static void DrawMenu()
    {
        if (!Menu || !CanUse()) { Menu = false; return; }

        float s = Screen.height / 720f;
        GUI.matrix = Matrix4x4.Scale(new Vector3(s, s, 1));
        float x = Screen.width / s - 400;
        float y = 80;

        foreach (var p in PlayerControl.AllPlayerControls)
        {
            if (p == null || p == PlayerControl.LocalPlayer || p.Data == null
                || p.Data.IsDead || p.Data.Disconnected) continue;

            if (GUI.Button(new Rect(x, y, 180, 36), p.Data.PlayerName))
            {
                Menu = false;
                PlayerControl.LocalPlayer.RpcShapeshift(p, true);
                return;
            }
            y += 40;
        }
    }
}

public class MetaButton : MonoBehaviour
{
    public MetaButton(IntPtr ptr) : base(ptr) { }

    void Update()
    {
        try { Meta.Tick(); }
        catch (Exception e) { Meta.LogOnce(e); }
    }

    void OnGUI()
    {
        try { Meta.DrawMenu(); }
        catch (Exception e) { Meta.LogOnce(e); }
    }
}

// adiciona a regiao "CriCri BR" na lista de servidores do jogo
[HarmonyPatch(typeof(ServerManager), nameof(ServerManager.LoadServers))]
static class CriCriRegionPatch
{
    static void Postfix() => CriCriRegion.Add();
}

static class CriCriRegion
{
    const string Nome = "CriCri BR";
    const string Endereco = "https://cricribr.com.br";
    const ushort Porta = 443;

    internal static void Add()
    {
        try
        {
            if (ServerManager.Instance == null) return;
            var info = new ServerInfo(Nome + "-Master-1", Endereco, Porta, false);
            var servers = new Il2CppReferenceArray<ServerInfo>(new[] { info });
            var region = new StaticHttpRegionInfo(Nome, StringNames.NoTranslation, Endereco, servers).Cast<IRegionInfo>();
            ServerManager.Instance.AddOrUpdateRegion(region);
            Plugin.Instance.Log.LogInfo("Regiao adicionada: " + Nome);
        }
        catch (Exception e) { Plugin.Instance.Log.LogError("Falha ao adicionar regiao: " + e); }
    }
}
