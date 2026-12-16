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
    /// Tool names the AI will call
    /// </summary>
    public const string StrokeToolName = "tcode_stroke";
    public const string StopToolName = "tcode_stop";
    public const string ConnectToolName = "tcode_connect";
    public const string DisconnectToolName = "tcode_disconnect";
    public const string StoryToolName = "tcode_story";
    public const string WaitToolName = "tcode_wait";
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