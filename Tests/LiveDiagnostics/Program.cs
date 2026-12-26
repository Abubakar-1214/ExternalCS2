using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LiveDiagnostics;

/// <summary>
/// Read-only live memory probe for cs2.exe. Mirrors the entity-list walk used by
/// GameData / EntityBase and prints each raw field so the data layer can be
/// checked against ground truth. Never writes to the game process.
/// Usage: LiveDiagnostics [offsetsDir] [--entities N]
/// </summary>
internal static class Program
{
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress,
        [Out] byte[] lpBuffer, int dwSize, out IntPtr lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MemoryBasicInformation lpBuffer, nuint dwLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    private static string DescribeRegion(IntPtr handle, IntPtr address)
    {
        if (VirtualQueryEx(handle, address, out var info, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
            return "VirtualQueryEx failed";
        return $"base=0x{info.BaseAddress.ToInt64():X} size=0x{(long)info.RegionSize:X} allocateProtect=0x{info.AllocationProtect:X} protect=0x{info.Protect:X} type=0x{info.Type:X}";
    }

    private static bool IsHeapPointer(ulong value) => value >= 0x0000030000000000UL && value <= 0x0000038000000000UL;

    /// <summary>
    /// Scans the client.dll image for a slot that reaches the entity list block
    /// holding the local pawn. Prints the module-relative offset of any match.
    /// </summary>
    private static void ScanEntityList(IntPtr handle, Reader r, Process process, IntPtr clientBase, int moduleSize, IntPtr localPawn)
    {
        if (localPawn == IntPtr.Zero)
        {
            Console.WriteLine("[Scan] local pawn is null, skipping");
            return;
        }

        var seenH = new HashSet<ulong>();
        var slots = new List<(long rel, ulong h)>();
        var buffer = new byte[0x100000];
        var end = clientBase.ToInt64() + moduleSize;
        var regionCount = 0;
        for (var address = clientBase.ToInt64(); address < end;)
        {
            if (VirtualQueryEx(handle, (IntPtr)address, out var info, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
            {
                Console.WriteLine($"[Scan] VirtualQueryEx failed at 0x{address:X} err={Marshal.GetLastWin32Error()}");
                break;
            }
            regionCount++;
            var regionSize = (long)info.RegionSize;
            if (regionCount <= 8)
                Console.WriteLine($"[Scan] region 0x{info.BaseAddress.ToInt64():X} size=0x{regionSize:X} state=0x{info.State:X} protect=0x{info.Protect:X}");
            // Only committed, readable, non-executable regions can hold pointers.
            var readable = info.State == 0x1000 && (info.Protect & 0x100) == 0 && (info.Protect & 0x01) == 0 && info.Protect != 0;
            if (readable)
            {
                for (var chunk = address; chunk < address + regionSize;)
                {
                    var size = (int)Math.Min(buffer.Length, address + regionSize - chunk);
                    if (size < 8) break;
                    var data = new byte[size];
                    if (r.TryRead((IntPtr)chunk, data))
                    {
                        for (var off = 0; off + 8 <= size; off += 8)
                        {
                            var value = BitConverter.ToUInt64(data, off);
                            if (IsHeapPointer(value) && seenH.Add(value))
                                slots.Add((chunk + off - clientBase.ToInt64(), value));
                        }
                    }
                    chunk += size;
                }
            }
            address += regionSize;
        }

        var moduleSize2 = moduleSize;
        Console.WriteLine($"[Scan] client.dll moduleSize=0x{moduleSize2:X} scannedEnd=0x{end:X}");
        Console.WriteLine($"[Scan] heap-pointer slots in client.dll writable memory: {slots.Count}");
        var seenBlocks = new HashSet<ulong>();
        var checkedBlocks = 0;
        var pawn = (ulong)localPawn.ToInt64();
        foreach (var (rel, h) in slots)
        {
            if (!r.TryRead((IntPtr)(h + 0x10), 8, out var blockBytes)) continue;
            var block = BitConverter.ToUInt64(blockBytes, 0);
            if (!IsHeapPointer(block) || !seenBlocks.Add(block)) continue;
            if (++checkedBlocks > 4000) break;
            if (!r.TryRead((IntPtr)block, 0xE000, out var blockData)) continue;
            var plausible = 0;
            var hasPawn = false;
            for (var k = 0; k < 512; k++)
            {
                var value = BitConverter.ToUInt64(blockData, k * 0x70);
                if (value == pawn) hasPawn = true;
                if (IsHeapPointer(value)) plausible++;
            }
            if (hasPawn || plausible >= 10)
                Console.WriteLine($"[Scan] candidate slot offset=0x{rel:X} (0x{rel + 0x10:X} as block pointer) -> block=0x{block:X} plausibleEntities={plausible} hasLocalPawn={hasPawn}");
            if (hasPawn)
                DumpBlock(r, h, block, blockData);
        }
        Console.WriteLine($"[Scan] checked {checkedBlocks} block candidates");
    }

    private static void DumpBlock(Reader r, ulong entityListCandidate, ulong block, byte[] blockData)
    {
        Console.WriteLine($"[Scan]   entityList=0x{entityListCandidate:X} block0=0x{block:X} (via *(entityList+0x10))");
        var shown = 0;
        for (var index = 0; index < 512 && shown < 14; index++)
        {
            var entity = BitConverter.ToUInt64(blockData, index * 0x70);
            if (!IsHeapPointer(entity)) continue;
            var pawnHandle = r.Int((IntPtr)entity + 0x6BC, out var okHandle);
            var name = r.String((IntPtr)entity + 0x6FC, 24);
            var pawn = ResolveHandle(r, (IntPtr)entityListCandidate, pawnHandle);
            var lifeState = pawn != IntPtr.Zero ? r.Byte(pawn + 0x354, out _) : (byte)0xFF;
            var health = pawn != IntPtr.Zero ? r.Int(pawn + 0x34C, out _) : -1;
            var team = pawn != IntPtr.Zero ? r.Byte(pawn + 0x3E7, out _) : (byte)0xFF;
            var scene = pawn != IntPtr.Zero ? r.Ptr(pawn + 0x330, out _) : IntPtr.Zero;
            var dormant = scene != IntPtr.Zero ? r.Byte(scene + 0x103, out _) : (byte)0xFF;
            Console.WriteLine($"[Scan]   idx={index,3} ent=0x{entity:X} hPawn=0x{(okHandle ? (uint)pawnHandle : 0):X8} pawn=0x{pawn.ToInt64():X} lifeState={(pawn != IntPtr.Zero ? lifeState.ToString() : "?")} health={(pawn != IntPtr.Zero ? health.ToString() : "?")} team={(pawn != IntPtr.Zero ? team.ToString() : "?")} dormant={(scene != IntPtr.Zero ? dormant.ToString() : "n/a")} name=\"{name}\"");
            shown++;
        }
    }

    private sealed class Reader
    {
        private readonly IntPtr _handle;
        public Reader(IntPtr handle) => _handle = handle;

        public bool TryRead(IntPtr address, byte[] buffer)
        {
            if (address == IntPtr.Zero) return false;
            return ReadProcessMemory(_handle, address, buffer, buffer.Length, out var read) && read == buffer.Length;
        }

        public bool TryRead(IntPtr address, int size, out byte[] data)
        {
            data = new byte[size];
            return TryRead(address, data);
        }

        public byte Byte(IntPtr address, out bool ok)
        {
            var b = new byte[1];
            ok = TryRead(address, b);
            return b[0];
        }

        public int Int(IntPtr address, out bool ok)
        {
            var b = new byte[4];
            ok = TryRead(address, b);
            return BitConverter.ToInt32(b, 0);
        }

        public IntPtr Ptr(IntPtr address, out bool ok)
        {
            var b = new byte[8];
            ok = TryRead(address, b);
            return (IntPtr)BitConverter.ToInt64(b, 0);
        }

        public Vector3 Vec3(IntPtr address, out bool ok)
        {
            var b = new byte[12];
            ok = TryRead(address, b);
            return new Vector3(BitConverter.ToSingle(b, 0), BitConverter.ToSingle(b, 4), BitConverter.ToSingle(b, 8));
        }

        public string String(IntPtr address, int maxLength)
        {
            var b = new byte[maxLength];
            if (!TryRead(address, b)) return "<unreadable>";
            var end = Array.IndexOf(b, (byte)0);
            if (end < 0) end = b.Length;
            var sb = new StringBuilder(end);
            foreach (var c in b.AsSpan(0, end))
            {
                if (c >= 32 && c < 127) sb.Append((char)c);
                else sb.Append('.');
            }
            return sb.ToString();
        }
    }

    private static int Main(string[] args)
    {
        var entityCount = 64;
        var probe = false;
        var scan = false;
        int? entityListOverride = null;
        var offsetsDir = (string?)null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--entities" && i + 1 < args.Length && int.TryParse(args[i + 1], out var n))
            {
                entityCount = n;
                i++;
            }
            else if (args[i] == "--probe")
            {
                probe = true;
            }
            else if (args[i] == "--scan")
            {
                scan = true;
            }
            else if (args[i] == "--entitylist" && i + 1 < args.Length)
            {
                var text = args[i + 1].StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? args[i + 1][2..] : args[i + 1];
                if (int.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out var parsed))
                    entityListOverride = parsed;
                i++;
            }
            else if (Directory.Exists(args[i]))
            {
                offsetsDir = args[i];
            }
        }

        offsetsDir ??= FindOffsetsDir();
        if (offsetsDir == null)
        {
            Console.WriteLine("[LiveDiag] offsets dir with offsets.json + client_dll.json not found.");
            return 2;
        }
        Console.WriteLine($"[LiveDiag] offsets dir: {offsetsDir}");

        var offsetInts = LoadClientOffsets(offsetsDir);
        var classes = LoadClasses(offsetsDir);
        var dwEntityList = offsetInts["dwEntityList"];
        if (entityListOverride.HasValue)
        {
            dwEntityList = entityListOverride.Value;
            Console.WriteLine($"[LiveDiag] dwEntityList overridden to 0x{dwEntityList:X}");
        }
        var dwLocalPlayerController = offsetInts["dwLocalPlayerController"];
        var dwLocalPlayerPawn = offsetInts["dwLocalPlayerPawn"];

        var mLifeState = Field(classes, "C_BaseEntity", "m_lifeState");
        var mHealth = Field(classes, "C_BaseEntity", "m_iHealth");
        var mTeamNum = Field(classes, "C_BaseEntity", "m_iTeamNum");
        var mGameSceneNode = Field(classes, "C_BaseEntity", "m_pGameSceneNode");
        var mDormant = Field(classes, "CGameSceneNode", "m_bDormant");
        var mModelState = Field(classes, "CSkeletonInstance", "m_modelState");
        var mFlags = Field(classes, "C_BaseEntity", "m_fFlags");
        var mhPawn = Field(classes, "CBasePlayerController", "m_hPawn");
        var mName = Field(classes, "CBasePlayerController", "m_iszPlayerName");
        var mVecOrigin = TryField(classes, "CGameSceneNode", "m_vecOrigin");

        Console.WriteLine($"[LiveDiag] offsets: dwEntityList=0x{dwEntityList:X} dwLocalPlayerController=0x{dwLocalPlayerController:X} dwLocalPlayerPawn=0x{dwLocalPlayerPawn:X}");
        Console.WriteLine($"[LiveDiag] fields: m_lifeState=0x{mLifeState:X} m_iHealth=0x{mHealth:X} m_iTeamNum=0x{mTeamNum:X} m_pGameSceneNode=0x{mGameSceneNode:X} m_bDormant=0x{mDormant:X} m_modelState=0x{mModelState:X} m_fFlags=0x{mFlags:X} m_hPawn=0x{mhPawn:X} m_iszPlayerName=0x{mName:X} m_vecOrigin={(mVecOrigin.HasValue ? $"0x{mVecOrigin.Value:X}" : "n/a")}");

        var processes = Process.GetProcessesByName("cs2");
        Console.WriteLine($"[LiveDiag] cs2 processes: {processes.Length} ({string.Join(",", processes.Select(p => p.Id))})");
        if (processes.Length == 0)
        {
            Console.WriteLine("[LiveDiag] cs2.exe not running.");
            return 2;
        }

        foreach (var process in processes)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                var clientBase = FindModuleBase(process, "client.dll");
                if (clientBase == IntPtr.Zero)
                {
                    Console.WriteLine($"[LiveDiag] pid={process.Id}: client.dll not found");
                    continue;
                }

                handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, process.Id);
                if (handle == IntPtr.Zero)
                    handle = OpenProcess(ProcessVmRead | ProcessQueryLimitedInformation, false, process.Id);
                Console.WriteLine($"[LiveDiag] pid={process.Id} client.dll base=0x{clientBase.ToInt64():X} handle=0x{handle.ToInt64():X} lastError={Marshal.GetLastWin32Error()}");
                if (handle == IntPtr.Zero) continue;

                var r = new Reader(handle);
                var entityList = r.Ptr(clientBase + dwEntityList, out var okList);
                var localController = r.Ptr(clientBase + dwLocalPlayerController, out var okLc);
                var localPawn = r.Ptr(clientBase + dwLocalPlayerPawn, out var okLp);
                Console.WriteLine($"[LiveDiag] entityList=0x{entityList.ToInt64():X} (ok={okList}) localController=0x{localController.ToInt64():X} (ok={okLc}) localPawn=0x{localPawn.ToInt64():X} (ok={okLp})");

                var localHandle = r.Int(localController + mhPawn, out var okLch);
                var localPawnFromHandle = ResolveHandle(r, entityList, localHandle);
                Console.WriteLine($"[LiveDiag] local controller.m_hPawn=0x{localHandle:X} (ok={okLch}) -> pawn=0x{localPawnFromHandle.ToInt64():X}");
                DumpPawn(r, "local", localPawn, mLifeState, mHealth, mTeamNum, mGameSceneNode, mDormant, mModelState, mFlags, mVecOrigin);

                if (scan)
                    ScanEntityList(handle, r, process, clientBase, ModuleSize(process, "client.dll"), localPawn);

                var controllersNonZero = 0;
                var pawnsNonZero = 0;
                var sceneNonZero = 0;
                var lifeZero = 0;
                var healthPositive = 0;
                var teamValid = 0;
                var notDormant = 0;
                var appAlive = 0;
                var unreadablePawn = 0;
                var listEntry = r.Ptr(entityList + 8 * 0 + 16, out var okEntry);
                Console.WriteLine($"[LiveDiag] entity block0 listEntry=0x{listEntry.ToInt64():X} (ok={okEntry})");

                if (probe)
                {
                    Console.WriteLine($"[Probe] client.dll region: {DescribeRegion(handle, clientBase)}");
                    var engineBase = FindModuleBase(process, "engine2.dll");
                    if (engineBase != IntPtr.Zero)
                    {
                        var build = r.Int(engineBase + 10175188, out var okBuild);
                        var maxClients = r.Int(engineBase + 10156912 + 576, out var okClients);
                        Console.WriteLine($"[Probe] engine2 base=0x{engineBase.ToInt64():X} dwBuildNumber={(okBuild ? build.ToString() : "?")} networkGameClient.maxClients={(okClients ? maxClients.ToString() : "?")}");
                    }
                    if (entityList != IntPtr.Zero)
                        Console.WriteLine($"[Probe] entityList target region: {DescribeRegion(handle, entityList)}");
                    Console.WriteLine($"[Probe] clientBase+dwEntityList slot region: {DescribeRegion(handle, clientBase + dwEntityList)}");
                    foreach (var (label, address) in new[]
                             {
                                 ("clientBase+dwEntityList", clientBase + dwEntityList),
                                 ("clientBase+dwEntityList-8", clientBase + dwEntityList - 8),
                                 ("clientBase+dwEntityList+8", clientBase + dwEntityList + 8),
                                 ("entityList", entityList),
                                 ("entityList+0x10", entityList + 0x10),
                             })
                    {
                        if (r.TryRead(address, 32, out var bytes))
                            Console.WriteLine($"[Probe] {label} @0x{address.ToInt64():X}: {Convert.ToHexString(bytes)}");
                        else
                            Console.WriteLine($"[Probe] {label} @0x{address.ToInt64():X}: <unreadable>");
                    }

                    // Scan forward from the entity-list slot for values that look like heap pointers (0x32... range seen on this process).
                    const int scanSize = 0x2000;
                    var block = new byte[scanSize];
                    for (var baseOffset = -0x400; baseOffset < 0x4000; baseOffset += scanSize)
                    {
                        var addr = clientBase + dwEntityList + baseOffset;
                        if (!r.TryRead(addr, block)) continue;
                        for (var off = 0; off + 8 <= block.Length; off += 0x10)
                        {
                            var val = BitConverter.ToUInt64(block, off);
                            if (val > 0x0000030000000000UL && val < 0x0000040000000000UL)
                                Console.WriteLine($"[Probe] slot 0x{addr.ToInt64() + off - clientBase.ToInt64():X} (+0x{baseOffset + off:X} from dwEntityList) = 0x{val:X}");
                        }
                    }

                    if (r.TryRead(entityList, 0x200, out var entBytes))
                    {
                        for (var off = 0; off + 8 <= entBytes.Length; off += 8)
                        {
                            var val = BitConverter.ToUInt64(entBytes, off);
                            if (val > 0x0000030000000000UL && val < 0x0000040000000000UL)
                                Console.WriteLine($"[Probe] ptr@entityList+0x{off:X} = 0x{val:X}");
                        }
                    }
                }

                for (var index = 0; index < entityCount; index++)
                {
                    var controller = r.Ptr(listEntry + 112 * (index & 0x1FF), out _);
                    if (controller == IntPtr.Zero) continue;
                    controllersNonZero++;

                    var name = r.String(controller + mName, 32);
                    var pawnHandle = r.Int(controller + mhPawn, out var okHandle);
                    var pawn = ResolveHandle(r, entityList, pawnHandle);
                    if (pawn != IntPtr.Zero) pawnsNonZero++;

                    var lifeState = r.Byte(pawn + mLifeState, out var okLife);
                    var health = r.Int(pawn + mHealth, out var okHealth);
                    var team = r.Byte(pawn + mTeamNum, out var okTeam);
                    var sceneNode = r.Ptr(pawn + mGameSceneNode, out var okScene);
                    if (sceneNode != IntPtr.Zero) sceneNonZero++;
                    var dormant = sceneNode != IntPtr.Zero ? r.Byte(sceneNode + mDormant, out _) : (byte)0xFF;
                    var modelState = sceneNode != IntPtr.Zero ? r.Ptr(sceneNode + mModelState + 128, out _) : IntPtr.Zero;
                    var flags = r.Int(pawn + mFlags, out _);
                    var origin = Vector3.Zero;
                    if (sceneNode != IntPtr.Zero && mVecOrigin.HasValue)
                        origin = r.Vec3(sceneNode + mVecOrigin.Value, out _);

                    if (pawn != IntPtr.Zero && !(okLife && okHealth && okTeam)) unreadablePawn++;
                    if (okLife && lifeState == 0) lifeZero++;
                    if (okHealth && health > 0) healthPositive++;
                    if (okTeam && (team == 2 || team == 3)) teamValid++;
                    if (sceneNode != IntPtr.Zero && dormant == 0) notDormant++;
                    var alive = pawn != IntPtr.Zero && okLife && lifeState == 0 && okHealth && health > 0 && okTeam &&
                                (team == 2 || team == 3) && sceneNode != IntPtr.Zero && dormant == 0;
                    if (alive) appAlive++;

                    Console.WriteLine($"[LiveDiag] idx={index,2} ctrl=0x{controller.ToInt64():X} name=\"{name}\" hPawn=0x{pawnHandle & 0xFFFFFFFF:X8} pawn=0x{pawn.ToInt64():X} lifeState={(okLife ? lifeState.ToString() : "?")} health={(okHealth ? health.ToString() : "?")} team={(okTeam ? team.ToString() : "?")} scene=0x{sceneNode.ToInt64():X} dormant={(sceneNode != IntPtr.Zero ? dormant.ToString() : "n/a")} flags=0x{flags:X} modelState=0x{modelState.ToInt64():X} origin=({origin.X:F1},{origin.Y:F1},{origin.Z:F1})");
                }

                Console.WriteLine($"[LiveDiag] SUMMARY pid={process.Id} indices={entityCount} controllers={controllersNonZero} pawns={pawnsNonZero} unreadablePawns={unreadablePawn} lifeState==0:{lifeZero} health>0:{healthPositive} team2or3:{teamValid} sceneNode!=0:{sceneNonZero} !dormant:{notDormant} appAlive={appAlive}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LiveDiag] pid={process.Id} error: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (handle != IntPtr.Zero) CloseHandle(handle);
            }
        }

        return 0;
    }

    private static void DumpPawn(Reader r, string label, IntPtr pawn, int mLifeState, int mHealth, int mTeamNum,
        int mGameSceneNode, int mDormant, int mModelState, int mFlags, int? mVecOrigin)
    {
        if (pawn == IntPtr.Zero)
        {
            Console.WriteLine($"[LiveDiag] {label}: pawn is null");
            return;
        }
        var lifeState = r.Byte(pawn + mLifeState, out var okLife);
        var health = r.Int(pawn + mHealth, out var okHealth);
        var team = r.Byte(pawn + mTeamNum, out var okTeam);
        var scene = r.Ptr(pawn + mGameSceneNode, out var okScene);
        var dormant = scene != IntPtr.Zero ? r.Byte(scene + mDormant, out _) : (byte)0xFF;
        var modelState = scene != IntPtr.Zero ? r.Ptr(scene + mModelState + 128, out _) : IntPtr.Zero;
        var flags = r.Int(pawn + mFlags, out _);
        var origin = scene != IntPtr.Zero && mVecOrigin.HasValue ? r.Vec3(scene + mVecOrigin.Value, out _) : Vector3.Zero;
        Console.WriteLine($"[LiveDiag] {label}: pawn=0x{pawn.ToInt64():X} lifeState={(okLife ? lifeState.ToString() : "?")} health={(okHealth ? health.ToString() : "?")} team={(okTeam ? team.ToString() : "?")} scene=0x{scene.ToInt64():X} (ok={okScene}) dormant={(scene != IntPtr.Zero ? dormant.ToString() : "n/a")} flags=0x{flags:X} modelState=0x{modelState.ToInt64():X} origin=({origin.X:F1},{origin.Y:F1},{origin.Z:F1})");
    }

    private static IntPtr ResolveHandle(Reader r, IntPtr entityList, int handle)
    {
        if (handle == 0 || handle == -1 || entityList == IntPtr.Zero) return IntPtr.Zero;
        var index = handle & 0x7FFF;
        if (index <= 0) return IntPtr.Zero;
        var listEntry = r.Ptr(entityList + 8 * (index >> 9) + 16, out _);
        if (listEntry == IntPtr.Zero) return IntPtr.Zero;
        return r.Ptr(listEntry + 112 * (index & 0x1FF), out _);
    }

    private static IntPtr FindModuleBase(Process process, string moduleName)
    {
        try
        {
            foreach (ProcessModule module in process.Modules)
            {
                if (module.ModuleName.Equals(moduleName, StringComparison.OrdinalIgnoreCase))
                    return module.BaseAddress;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LiveDiag] module enumeration failed: {ex.Message}");
        }
        return IntPtr.Zero;
    }

    private static int ModuleSize(Process process, string moduleName)
    {
        try
        {
            foreach (ProcessModule module in process.Modules)
            {
                if (module.ModuleName.Equals(moduleName, StringComparison.OrdinalIgnoreCase))
                    return module.ModuleMemorySize;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LiveDiag] module size lookup failed: {ex.Message}");
        }
        return 0;
    }

    private static string? FindOffsetsDir()
    {
        var candidates = new List<string>
        {
            Path.Combine(Directory.GetCurrentDirectory(), "offsets"),
            Path.Combine(Directory.GetCurrentDirectory(), "publish", "offsets"),
            Path.Combine(AppContext.BaseDirectory, "offsets"),
            @"E:\Desktop\externalCS2\publish\offsets"
        };
        return candidates.FirstOrDefault(d =>
            File.Exists(Path.Combine(d, "offsets.json")) && File.Exists(Path.Combine(d, "client_dll.json")));
    }

    private static Dictionary<string, int> LoadClientOffsets(string offsetsDir)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(offsetsDir, "offsets.json")));
        var client = doc.RootElement.GetProperty("client.dll");
        var result = new Dictionary<string, int>();
        foreach (var name in new[] { "dwEntityList", "dwLocalPlayerController", "dwLocalPlayerPawn" })
        {
            if (!client.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number)
                throw new InvalidOperationException($"offsets.json missing client.dll.{name}");
            result[name] = prop.GetInt32();
        }
        return result;
    }

    private static Dictionary<string, Dictionary<string, int>> LoadClasses(string offsetsDir)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(offsetsDir, "client_dll.json")));
        var classesElem = doc.RootElement.GetProperty("client.dll").GetProperty("classes");
        var classes = new Dictionary<string, Dictionary<string, int>>();
        foreach (var classProp in classesElem.EnumerateObject())
        {
            var fields = new Dictionary<string, int>();
            if (classProp.Value.TryGetProperty("fields", out var fieldsElem))
            {
                foreach (var field in fieldsElem.EnumerateObject())
                {
                    var value = field.Value;
                    if (value.ValueKind == JsonValueKind.Number)
                        fields[field.Name] = value.GetInt32();
                    else if (value.ValueKind == JsonValueKind.Object &&
                             value.TryGetProperty("offset", out var offsetProp) &&
                             offsetProp.ValueKind == JsonValueKind.Number)
                        fields[field.Name] = offsetProp.GetInt32();
                }
            }
            classes[classProp.Name] = fields;
        }
        return classes;
    }

    private static int Field(Dictionary<string, Dictionary<string, int>> classes, string className, string fieldName)
    {
        var value = TryField(classes, className, fieldName);
        if (value.HasValue) return value.Value;
        throw new InvalidOperationException($"Field {className}.{fieldName} not found in client_dll.json");
    }

    private static int? TryField(Dictionary<string, Dictionary<string, int>> classes, string className, string fieldName)
    {
        return classes.TryGetValue(className, out var fields) && fields.TryGetValue(fieldName, out var value)
            ? value
            : null;
    }
}
