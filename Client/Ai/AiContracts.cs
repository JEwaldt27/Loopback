// Shapes shared by the browser and the server for the AI assistant.
//
// They live in Client because Server already references Client, so one definition serves
// both ends and a rename can't leave the two disagreeing about the wire format.
namespace Client.Ai;

/// <summary>Which service a key belongs to. Stored lower-case; compared case-insensitively.</summary>
public static class AiProviders
{
    public const string OpenAi = "openai";
    public const string Anthropic = "anthropic";
    public const string Gemini = "gemini";

    public static readonly string[] All = { OpenAi, Anthropic, Gemini };

    public static string DisplayName(string provider) => provider switch
    {
        OpenAi => "OpenAI (ChatGPT)",
        Anthropic => "Claude (Anthropic)",
        Gemini => "Google Gemini",
        _ => provider,
    };

    // Shown as the placeholder in the settings dialog and used when the user saves a key
    // without naming a model. Deliberately a current, widely-available model per provider
    // rather than the cheapest — a wrong answer about a drawing costs more than tokens.
    public static string DefaultModel(string provider) => provider switch
    {
        OpenAi => "gpt-5",
        Anthropic => "claude-opus-5-5",
        Gemini => "gemini-2.5-pro",
        _ => "",
    };

    public static bool IsKnown(string? provider) =>
        provider != null && All.Contains(provider.ToLowerInvariant());
}

/// <summary>
/// What the settings dialog is told about a saved key. Deliberately carries no key material:
/// the browser never receives one back, not even the key it just sent.
/// </summary>
public sealed class AiKeyStatus
{
    public string Provider { get; set; } = "";
    public bool HasKey { get; set; }
    public string Last4 { get; set; } = "";
    public string Model { get; set; } = "";
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>Saving a key. Model may be blank, in which case the provider default is used.</summary>
public sealed class AiKeyRequest
{
    public string Provider { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
}

/// <summary>A question plus the drawing it is about.</summary>
public sealed class AiAskRequest
{
    public string Provider { get; set; } = "";
    public string Question { get; set; } = "";
    /// <summary>The compact projection of the document — see DiagramProjection.</summary>
    public string Projection { get; set; } = "";
    /// <summary>Name of the sheet the user is looking at, so "this sheet" resolves.</summary>
    public string ActiveSheet { get; set; } = "";
}

/// <summary>
/// One proposed change. Every field is optional because one shape serves every operation —
/// a flat record survives a model that fills in a field the operation doesn't use, where a
/// per-operation union would simply fail to deserialize.
/// </summary>
public sealed class AiEdit
{
    /// <summary>One of <see cref="AiEditOps"/>.</summary>
    public string Op { get; set; } = "";

    public string? Sheet { get; set; }      // "s0"
    public string? Node { get; set; }       // "n12"
    public string? Cable { get; set; }      // "c7"
    public string? Text { get; set; }       // "t2"
    public int? Port { get; set; }          // index into the node's ports

    /// <summary>The value the model believes is there now. Checked before applying.</summary>
    public string? From { get; set; }
    public string? To { get; set; }

    // add_cable only: the far end.
    public string? ToNode { get; set; }
    public int? ToPort { get; set; }
    public string? CableType { get; set; }

    /// <summary>One short line for the review list. The model is asked to always fill this.</summary>
    public string? Reason { get; set; }
}

public static class AiEditOps
{
    public const string SetDeviceLabel = "set_device_label";
    public const string SetDeviceCategory = "set_device_category";
    public const string SetPortName = "set_port_name";
    public const string SetPortType = "set_port_type";
    public const string SetCableLabel = "set_cable_label";
    public const string SetCableType = "set_cable_type";
    public const string SetText = "set_text";
    public const string SetSheetName = "set_sheet_name";
    public const string DeleteCable = "delete_cable";
    public const string DeleteDevice = "delete_device";
    public const string AddCable = "add_cable";

    public static readonly string[] All =
    {
        SetDeviceLabel, SetDeviceCategory, SetPortName, SetPortType,
        SetCableLabel, SetCableType, SetText, SetSheetName,
        DeleteCable, DeleteDevice, AddCable,
    };

    /// <summary>Removes something from the drawing — shown with a warning and never pre-ticked.</summary>
    public static bool IsDestructive(string op) => op is DeleteCable or DeleteDevice;
}

/// <summary>What the server sends back for a question.</summary>
public sealed class AiAskResponse
{
    /// <summary>Prose answer, always present when Error is null.</summary>
    public string Answer { get; set; } = "";

    /// <summary>Proposed changes, possibly empty. Nothing is applied until the user accepts.</summary>
    public List<AiEdit> Edits { get; set; } = new();

    /// <summary>Set when the call failed; Answer and Edits are then meaningless.</summary>
    public string? Error { get; set; }

    public string Model { get; set; } = "";
}
