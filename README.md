# AreaRepair

Repair all pieces within a sphere centered around the target build piece when using the hammer to repair. 

The repair area radius can be configured.

The repair info messages will indicate how many pieces were repaired, how many require a missing workstation, and how many do not need repair.

Uses ServerSync.
## Building for Valheim 1.0.32

Use Visual Studio with the .NET desktop workload. Install BepInEx 5 and publicize the Valheim, utils and guiutils assemblies in valheim_Data/Managed/publicized_assemblies. Restore NuGet packages and build the solution in Release. Pass GamePath and BepInExPath as MSBuild properties if the default Steam and r2modman paths differ. Copy the resulting plugin DLL into BepInEx/plugins.
Install the .NET Framework 4.8 targeting pack and place ServerSync.dll from https://github.com/blaxxun-boop/ServerSync in libs/ before building. ILRepack bundles it into AreaRepair.dll.
