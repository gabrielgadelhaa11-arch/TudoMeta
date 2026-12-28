using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using AmongUs.GameOptions;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using Hazel;
using HarmonyLib;
using InnerNet;
using UnityEngine;

namespace MetaVibora;

[BepInPlugin("meta.vibora", "TudoMeta", "0.7.1")]
public class Plugin : BasePlugin
{
    internal const RoleTypes Viper = (RoleTypes)18;

    internal static Plugin Instance;
    internal static Harmony Harmony;
    internal static bool Armed;
    internal static bool Rede = true;
    internal static float Duracao = 30f, Recarga = 20f;


    public override void Load()
    {
        Instance = this;
        Duracao = Config.Bind("Meta", "Duracao", 30f, "Segundos transformado").Value;
        Recarga = Config.Bind("Meta", "Recarga", 20f, "Segundos de espera").Value;
        Rede = Config.Bind("Rede", "Ativar", true, "false = nao envia nenhuma mensagem propria do mod (so o host usa o meta)").Value;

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
            if (__instance == null || __0 == null || !Meta.Allowed(__instance)) return true;
            // pedido de outro jogador no meio da reuniao: ignora
            if (__instance != PlayerControl.LocalPlayer
                && (MeetingHud.Instance != null || ExileController.Instance != null)) return false;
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
        try { Meta.Track(__instance, __0); Meta.OnShifted(__instance, __0); }
        catch (Exception e) { Meta.LogOnce(e); }
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.StartMeeting))]
static class MeetingPatch
{
    static void Prefix() => Meta.OnMeeting();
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

    // jogador com o mod: true depois que o host mandou o estado
    internal static bool Synced;

    internal static void Write(MessageWriter w)
    {
        w.Write(on);
        w.Write((byte)limited.Count);
        foreach (var role in limited) w.Write((byte)role);
    }

    internal static void Apply(MessageReader rd)
    {
        var me = PlayerControl.LocalPlayer;
        bool had = me != null && me.Data != null && Has(me.Data.RoleType);

        bool newOn = rd.ReadBoolean();
        int n = rd.ReadByte();
        var list = new List<RoleTypes>();
        for (int i = 0; i < n; i++) list.Add((RoleTypes)rd.ReadByte());

        on = newOn;
        limited.Clear();
        foreach (var x in list) limited.Add(x);
        Synced = true;

        bool has = me != null && me.Data != null && Has(me.Data.RoleType);
        if (had && !has) Meta.Reset();
    }

    // entrou numa sala nova: esquece o estado da anterior
    internal static void ResetRemote()
    {
        on = false;
        limited.Clear();
        Synced = false;
    }

    internal static string Toggle(string arg)
    {
        if (!IsHost) return "Só o host pode usar.";
        if (arg != "on" && arg != "off") return "Use: /TudoMeta On ou /TudoMeta Off";
        on = arg == "on";
        if (!on) { Plugin.Armed = false; Meta.Revert(true); Meta.RevertRemote(true); }
        Net.Broadcast();
        return on ? "TudoMeta LIGADO" : "TudoMeta DESLIGADO";
    }

    internal static string Limit(string arg, bool block)
    {
        if (!IsHost) return "Só o host pode usar.";
        if (arg == "metavibora" || !Find(arg, out var role))
            return "Funções: tripulante, impostor, cientista, engenheiro, barulhento, fantasma, rastreador, detetive, vibora, anjo, influencer";
        if (role == RoleTypes.Shapeshifter) return "O Metamorfo já é meta de fábrica.";
        if (block) { Meta.Revert(true); Meta.RevertRemote(true); limited.Add(role); }
        else limited.Remove(role);
        Net.Broadcast();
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
        shifted.Clear();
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

    // host: esse jogador pode usar o meta? (o proprio host ou quem tem o mod)
    internal static bool Allowed(PlayerControl p)
    {
        var client = AmongUsClient.Instance;
        if (client == null || p == null || p.Data == null || !TudoMeta.Has(p.Data.RoleType)) return false;
        if (Freeplay) return p == PlayerControl.LocalPlayer;
        if (!client.AmHost) return false;
        return p == PlayerControl.LocalPlayer || Net.IsModded(p.OwnerId);
    }

    // quem esta transformado (o host acompanha todos)
    static readonly HashSet<byte> shifted = new();

    internal static void Track(PlayerControl who, PlayerControl target)
    {
        if (who == null) return;
        if (target != null && target != who) shifted.Add(who.PlayerId);
        else shifted.Remove(who.PlayerId);
    }

    static PlayerControl FindPlayer(byte id)
    {
        foreach (var p in PlayerControl.AllPlayerControls)
            if (p != null && p.PlayerId == id) return p;
        return null;
    }

    // host: volta ao normal quem tem o mod
    internal static void RevertRemote(bool animate)
    {
        var client = AmongUsClient.Instance;
        if (client == null || !client.AmHost || shifted.Count == 0) return;
        foreach (var id in new List<byte>(shifted))
        {
            var p = FindPlayer(id);
            if (p == null || p == PlayerControl.LocalPlayer || p.Data == null
                || p.Data.RoleType == RoleTypes.Shapeshifter || !Net.IsModded(p.OwnerId)) continue;
            try { p.RpcShapeshift(p, animate); }
            catch (Exception e) { LogOnce(e); }
        }
    }

    internal static void OnMeeting()
    {
        var client = AmongUsClient.Instance;
        if (client != null && (client.AmHost || Freeplay))
        {
            Revert(false);
            RevertRemote(false);
            return;
        }
        // jogador com o mod: o host ja devolve a forma, aqui so zera o botao
        Menu = false;
        if (Shifted) { Shifted = false; ReadyAt = Time.time + Plugin.Recarga; }
    }

    static MethodInfo cmdCheck;

    // pede a metamorfose: o host faz direto, os outros pedem pro host
    static void Request(PlayerControl target, bool animate)
    {
        var me = PlayerControl.LocalPlayer;
        var client = AmongUsClient.Instance;
        if (me == null || client == null) return;
        if (client.AmHost || Freeplay) { me.RpcShapeshift(target, animate); return; }

        cmdCheck ??= AccessTools.Method(typeof(PlayerControl), "CmdCheckShapeshift");
        if (cmdCheck == null) return;
        var ps = cmdCheck.GetParameters();
        if (ps.Length == 1) cmdCheck.Invoke(me, new object[] { target });
        else if (ps.Length == 2) cmdCheck.Invoke(me, new object[] { target, animate });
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

        return client.GameState == InnerNetClient.GameStates.Started;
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
        try { Request(PlayerControl.LocalPlayer, animate); }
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
        Net.Tick();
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
                Request(p, true);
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

// conversa entre quem tem o mod: so vai pro host / pra quem tem o mod,
// entao quem joga sem mod nunca recebe nada diferente
static class Net
{
    internal const byte Hello = 213, State = 214;

    static readonly HashSet<int> modded = new();
    static uint helloNet;
    static int tries;
    static float nextHello;

    internal static bool IsModded(int clientId) => modded.Contains(clientId);

    static void Send(int clientId, byte call, bool withState)
    {
        var c = AmongUsClient.Instance;
        var me = PlayerControl.LocalPlayer;
        if (c == null || me == null) return;
        var w = c.StartRpcImmediately(me.NetId, call, SendOption.Reliable, clientId);
        if (withState) TudoMeta.Write(w);
        c.FinishRpcImmediately(w);
    }

    // host: manda o estado atual (ligado/desligado + funcoes limitadas) pra todo mundo com o mod
    internal static void Broadcast()
    {
        var c = AmongUsClient.Instance;
        if (!Plugin.Rede || c == null || !c.AmHost) return;
        foreach (var id in new List<int>(modded))
        {
            try { Send(id, State, true); }
            catch (Exception e) { Meta.LogOnce(e); }
        }
    }

    // jogador com o mod: avisa o host que tem o mod (ate 3 tentativas)
    internal static void Tick()
    {
        var c = AmongUsClient.Instance;
        var me = PlayerControl.LocalPlayer;
        if (!Plugin.Rede || c == null || me == null || c.AmHost
            || c.NetworkMode == NetworkModes.FreePlay) return;

        if (me.NetId != helloNet)
        {
            helloNet = me.NetId;
            tries = 0;
            nextHello = Time.time + 3f; // espera a entrada na sala terminar
            TudoMeta.ResetRemote();
        }
        if (TudoMeta.Synced || tries >= 3 || Time.time < nextHello) return;

        tries++;
        nextHello = Time.time + 4f;
        try { Send(c.HostId, Hello, false); }
        catch (Exception e) { Meta.LogOnce(e); }
    }

    internal static void Handle(PlayerControl from, byte call, MessageReader rd)
    {
        var c = AmongUsClient.Instance;
        if (c == null || from == null) return;

        if (call == Hello)
        {
            if (!c.AmHost || from.AmOwner) return;
            modded.Add(from.OwnerId);
            Send(from.OwnerId, State, true);
        }
        else
        {
            // so vale se veio do host
            if (c.AmHost || from.OwnerId != c.HostId) return;
            TudoMeta.Apply(rd);
        }
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.HandleRpc))]
static class RpcPatch
{
    static bool Prefix(PlayerControl __instance, byte __0, MessageReader __1)
    {
        if (__0 != Net.Hello && __0 != Net.State) return true;
        try { Net.Handle(__instance, __0, __1); }
        catch (Exception e) { Meta.LogOnce(e); }
        return false;
    }
}
