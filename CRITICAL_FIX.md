# Critical Fix: Target Framework

## The Problem

The Voxta.Sdk.Modules package (version 1.13.2) targets **net11.0**, but our project was targeting **net10.0**. This is why all the Voxta SDK types were not being found!

## The Fix

Updated the `.csproj` file to target `net11.0` instead of `net10.0`.

## What Changed

**File:** `/opt/Voxta.Modules.TCode/Voxta.Modules.TCode.csproj`

```xml
<!-- Changed from net10.0 to net11.0 -->
<TargetFramework>net11.0</TargetFramework>
```

Also updated the package version:
```xml
<PackageReference Include="Voxta.Sdk.Modules" Version="1.13.2" ExcludeAssets="runtime" />
```

## Now Try Building Again

```bash
cd /opt/Voxta.Modules.TCode
dotnet restore
dotnet build
```

This should resolve most (if not all) of the "type or namespace not found" errors!

---

## About Project Location

**Question:** Should you move the project folder?

**Answer:** No, keep it where it is (`/opt/Voxta.Modules.TCode`). Here's why:

1. **Development Location:** `/opt/Voxta.Modules.TCode` is perfect for development
2. **Voxta Installation:** Voxta will look for modules in its own directories
3. **Deployment:** When you build, you can copy the output to wherever Voxta expects modules

### Finding Where Voxta Looks for Modules

Check these locations:
```bash
# Common locations
ls -la ~/.local/share/voxta/modules/
ls -la ~/.config/voxta/modules/
ls -la /opt/voxta/modules/

# Or search for voxta config
find ~ -name "*voxta*" -type d 2>/dev/null
```

### Workflow

1. **Develop** in `/opt/Voxta.Modules.TCode`
2. **Build** with `dotnet build`
3. **Deploy** by copying `bin/Debug/net11.0/` contents to Voxta's modules directory
4. **Test** in Voxta
5. **Repeat** as needed

---

## Expected Build Results

With the net11.0 target framework, you should now see:

✅ **Fewer errors** - The Voxta SDK types should be found  
✅ **Better IntelliSense** - Your IDE will understand the types  
✅ **Successful build** (hopefully!)

If you still get errors, they will be about:
- Specific API differences (method signatures, parameter types)
- Missing types that don't exist in this SDK version
- Namespace differences

These are much easier to fix than "namespace not found" errors!

---

## Summary

**Changes made:**
1. ✅ Updated target framework: `net10.0` → `net11.0`
2. ✅ Updated package version: `1.13.0` → `1.13.2`
3. ✅ Added `Microsoft.Extensions.Logging.Abstractions` package

**Next step:** Try building again! The errors should be dramatically reduced.

---

**Try the build and let me know what happens!** 🚀