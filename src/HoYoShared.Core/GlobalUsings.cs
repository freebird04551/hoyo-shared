global using System.Buffers;
global using System.Buffers.Binary;
global using System.Collections.Concurrent;
global using System.ComponentModel;
global using System.Diagnostics;
global using System.Runtime.ExceptionServices;
global using System.Runtime.InteropServices;
global using System.Security.Cryptography;
global using System.Text;
global using System.Text.Json;
global using System.Text.Json.Serialization;
global using Microsoft.Data.Sqlite;
global using Microsoft.Win32.SafeHandles;

global using ChunkKey = (string Md5, int Size);
global using AssetKey = (string Md5, long Size);
global using ChunkSource = (HoYoShared.Core.Entry File, HoYoShared.Core.Chunk Chunk);
global using ProviderMap = System.Collections.Generic.Dictionary<(string, int), (HoYoShared.Core.Entry File, HoYoShared.Core.Chunk Chunk)>;
