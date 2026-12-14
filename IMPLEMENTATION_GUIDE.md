# Voxta TCode Module - Implementation Guide

## Overview

This guide explains how to complete the two remaining pieces of the TCode module:
1. **Chat Augmentation Integration** (Tool Calling for device actions)
2. **Settings Loading** (Reading configuration from Voxta's settings system)

## Part 1: Chat Augmentation Integration

### What You Need to Implement

Based on the Voxta SDK examples, you need to use the **Tool Calling** system (not Actions) for device control. Tools are called by the AI during reply generation.

### Key Components

1. **Constants File** - Define tool names and augmentation keys
2. **Chat Augmentation Service** - Implements `IToolsChatAugmentationsService`
3. **Chat Augmentation Instance** - Implements `IToolsChatAugmentation` with actual tool handling
4. **Update VoxtaModule.cs** - Register the augmentation service properly

### Step 1: Create Constants File

Create `/home/jay/git/Voxta.Modules.TCode/TCodeConstants.cs`:

```csharp
using Voxta.Abstractions.Registration;

namespace Voxta.Modules.TCode;

public static class TCodeConstants
{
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
    public const string WaitToolName = "tcode_wait";
    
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
```