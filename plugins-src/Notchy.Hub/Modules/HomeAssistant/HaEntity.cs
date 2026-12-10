namespace Notchy.Hub.Modules.HomeAssistant;

/// <summary>What the island needs to know about one Home Assistant entity.</summary>
internal sealed record HaEntity(string Id, string Name, string State)
{
    public string Domain => HaDomains.DomainOf(Id);
    public bool IsOn => HaDomains.IsOn(Domain, State);
    public bool Unavailable => State is "unavailable" or "unknown";
}

/// <summary>
/// The entity domains Notchy shows and acts on. Locks, alarm panels, climate and the like are left
/// out on purpose: a stray click on the island must never unlock a door or disarm an alarm.
/// </summary>
internal static class HaDomains
{
    private static readonly HashSet<string> Toggle = ["light", "switch", "fan", "input_boolean", "cover"];
    private static readonly HashSet<string> Activate = ["scene", "script"];
    private static readonly HashSet<string> Press = ["button", "input_button"];

    public static string DomainOf(string entityId)
    {
        int dot = entityId.IndexOf('.');
        return dot > 0 ? entityId[..dot] : "";
    }

    public static bool Supported(string entityId)
    {
        string d = DomainOf(entityId);
        return Toggle.Contains(d) || Activate.Contains(d) || Press.Contains(d);
    }

    public static bool IsToggle(string domain) => Toggle.Contains(domain);

    public static bool IsOn(string domain, string state)
        => domain == "cover" ? state is "open" or "opening" : state == "on";

    /// <summary>The service a click calls: toggle for switch-like entities, turn_on for scenes and scripts, press for buttons.</summary>
    public static (string Domain, string Service) ServiceFor(string entityId)
    {
        string d = DomainOf(entityId);
        if (Toggle.Contains(d)) return (d, "toggle");
        if (Activate.Contains(d)) return (d, "turn_on");
        return (d, "press");
    }

    /// <summary>
    /// The service that switches the entity on or off (used by the focus timer): turn_on/turn_off for
    /// lights, switches, fans and input_booleans, open/close for covers; scenes, scripts and buttons
    /// just run, whatever <paramref name="on"/> says.
    /// </summary>
    public static (string Domain, string Service) ServiceFor(string entityId, bool on)
    {
        string d = DomainOf(entityId);
        if (d == "cover") return (d, on ? "open_cover" : "close_cover");
        if (Toggle.Contains(d)) return (d, on ? "turn_on" : "turn_off");
        return ServiceFor(entityId);
    }

    /// <summary>Short pt-BR state label for a tile.</summary>
    public static string StateLabel(HaEntity? e)
    {
        if (e == null) return "Aguardando…";
        if (e.Unavailable) return "Indisponível";
        return e.Domain switch
        {
            "cover" => e.State switch
            {
                "open" => "Aberta", "closed" => "Fechada", "opening" => "Abrindo…", "closing" => "Fechando…", _ => e.State,
            },
            "scene" => "Ativar",
            "script" => e.State == "on" ? "Executando…" : "Executar",
            "button" or "input_button" => "Pressionar",
            _ => e.State switch { "on" => "Ligado", "off" => "Desligado", _ => e.State },
        };
    }
}
