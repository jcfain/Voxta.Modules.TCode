### Step 2: Create Chat Augmentation Instance

Create `/home/jay/git/Voxta.Modules.TCode/ChatAugmentations/TCodeChatAugmentationInstance.cs`:

```csharp
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Voxta.Abstractions.Chats.Sessions;
using Voxta.Abstractions.Services.ChatAugmentations;
using Voxta.Model.Shared;
using Voxta.Modules.TCode.Services;

namespace Voxta.Modules.TCode.ChatAugmentations;

/// <summary>
/// Handles tool calls for TCode device control
/// </summary>
public sealed class TCodeChatAugmentationInstance(
    IChatSessionChatAugmentationApi session,
    TCodeService tCodeService,
    ILogger<TCodeChatAugmentationInstance> logger
) : IToolsChatAugmentation
{
    public ServiceTypes[] GetRequiredServiceTypes() => [];
    
    public IToolPermissionGrantWriter? GrantWriter => null;

    /// <summary>
    /// Define the tools available to the AI
    /// </summary>
    public ValueTask<IReadOnlyList<ChatTool>> GetToolsAsync(CancellationToken cancellationToken)
    {
        return ValueTask.FromResult<IReadOnlyList<ChatTool>>(
        [
            new ChatTool(
                TCodeConstants.StopToolName,
                "Stop all TCode device movement immediately.",
                ChatToolSchema.FromArguments([]),
                TCodeConstants.ContextKey
            )
            {
                AugmentationKey = TCodeConstants.AugmentationKey,
                Permission = ToolPermissionClass.Act,
                Display = ToolDisplayMode.Pill,
            },

            new ChatTool(
                TCodeConstants.ConnectToolName,
                "Connect to the TCode device.",
                ChatToolSchema.FromArguments([]),
                TCodeConstants.ContextKey
            )
            {
                AugmentationKey = TCodeConstants.AugmentationKey,
                Permission = ToolPermissionClass.Act,
                Display = ToolDisplayMode.Pill,
            },

            new ChatTool(
                TCodeConstants.DisconnectToolName,
                "Disconnect from the TCode device.",
                ChatToolSchema.FromArguments([]),
                TCodeConstants.ContextKey
            )
            {
                AugmentationKey = TCodeConstants.AugmentationKey,
                Permission = ToolPermissionClass.Act,
                Display = ToolDisplayMode.Pill,
            },
        ]);
    }

    /// <summary>
    /// Handle tool calls from the AI
    /// </summary>
    public ValueTask<ChatToolCallResult> CallToolAsync(
        string toolName,
        JsonElement? arguments,
        CancellationToken cancellationToken
    )
    {
        logger.LogInformation("Tool called: {ToolName}", toolName);
        
        try
        {
            switch (toolName)
            {
                case TCodeConstants.StrokeToolName:
                    return ValueTask.FromResult(HandleStroke(arguments));
                    
                case TCodeConstants.StopToolName:
                    tCodeService.HandleStop();
                    return ValueTask.FromResult(new ChatToolCallResult("Device stopped."));
                    
                case TCodeConstants.ConnectToolName:
                    // Note: Connect is async, but we can't await in this method
                    // You may need to make this async or use fire-and-forget
                    _ = tCodeService.Connect();
                    return ValueTask.FromResult(new ChatToolCallResult("Connecting to device..."));
                    
                case TCodeConstants.DisconnectToolName:
                    _ = tCodeService.Disconnect();
                    return ValueTask.FromResult(new ChatToolCallResult("Disconnecting from device..."));
                    
                default:
                    return ValueTask.FromResult(
                        new ChatToolCallResult($"Unknown tool: {toolName}", IsError: true)
                    );
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error handling tool {ToolName}", toolName);
            return ValueTask.FromResult(
                new ChatToolCallResult($"Device error: {ex.Message}", IsError: true)
            );
        }
    }

    /// <summary>
    /// Parse arguments and handle stroke action
    /// Handles all dynamic channel arguments based on device type
    /// </summary>
    private ChatToolCallResult HandleStroke(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } args)
            return new ChatToolCallResult("Invalid arguments for stroke.", IsError: true);

        var strokeArgs = new Dictionary<string, string>();
        
        // Get the device to know which channels are enabled
        var device = _tCodeService.GetSelectedDevice();
        var deviceModel = new Models.Device(device.DeviceType);
        
        // Parse all channel arguments dynamically
        foreach(var channelKV in deviceModel.ChannelsMap)
        {
            var channel = channelKV.Value;
            if(!channel.Enabled)
                continue;

            // Switch channels only have position
            if(channel.IsSwitch)
            {
                if (args.TryGetProperty(channel.PositionName, out var positionProp))
                    strokeArgs[channel.PositionName] = positionProp.ToString();
                continue;
            }

            // Regular channels have range, position, and speed
            if (args.TryGetProperty(channel.RangeName, out var rangeProp))
                strokeArgs[channel.RangeName] = rangeProp.ToString();
                
            if (args.TryGetProperty(channel.PositionName, out var positionProp))
                strokeArgs[channel.PositionName] = positionProp.ToString();
                
            if (args.TryGetProperty(channel.SpeedName, out var speedProp))
                strokeArgs[channel.SpeedName] = speedProp.ToString();
        }

        _tCodeService.HandleStroke(strokeArgs);
        
        return new ChatToolCallResult("Device stroke action executed.");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}