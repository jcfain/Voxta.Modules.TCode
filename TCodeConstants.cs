using Voxta.Abstractions.Registration;

namespace Voxta.Modules.TCode;

/// <summary>
/// Constants for the TCode module
/// </summary>
public static class TCodeConstants
{
    /// <summary>
    /// Service name for the module
    /// </summary>
    public const string ServiceName = "TCode";
    
    /// <summary>
    /// Context key for grouping tools in the UI
    /// </summary>
    public const string ContextKey = ServiceName;

    /// <summary>
    /// Context key the action-inference fallback registers its actions under.
    /// Deliberately distinct from <see cref="ContextKey"/> so the fallback's
    /// actions can never collide with the tool path's tools, which live under
    /// the module key. Only one of the two paths is ever active for a chat
    /// (chosen by whether the model supports tool calling), so there is no
    /// runtime overlap — this just keeps the two vocabularies cleanly separated.
    /// </summary>
    public const string ActionContextKey = ServiceName + "_actions";

    /// <summary>
    /// Action names the action-inference fallback offers. These are the
    /// non-tool-calling equivalent of the tool names below; the device runtime
    /// is the same, only the invocation mechanism differs.
    /// </summary>
    public const string StrokeActionName = "stroke";
    public const string StopActionName = "stop";
    public const string ConnectActionName = "connect";
    public const string DisconnectActionName = "disconnect";
    public const string WaitActionName = "wait";

    /// <summary>
    /// Tool names the AI will call
    /// </summary>
    public const string StrokeToolName = "tcode_stroke";
    public const string StopToolName = "tcode_stop";
    public const string ConnectToolName = "tcode_connect";
    public const string DisconnectToolName = "tcode_disconnect";
    public const string StoryToolName = "tcode_story";
    public const string SavePatternToolName = "tcode_save_pattern";
    public const string DeletePatternToolName = "tcode_delete_pattern";
    public const string SavePreferenceToolName = "tcode_save_preference";
    public const string DeletePreferenceToolName = "tcode_delete_preference";
    
    /// <summary>
    /// Augmentation key for this module
    /// </summary>
    public const string AugmentationKey = "tcode.device_control";
    
    /// <summary>
    /// List of augmentations and their descriptions
    /// </summary>
    public static readonly AugmentationKeyDescriptor[] Augmentations =
    [
        new(
            AugmentationKey,
            "TCode Device Control",
            "Controls TCode compatible devices for physical interaction"
        ),
    ];
}