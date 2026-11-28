// Copyright (c) Files Community
// Licensed under the MIT License.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace SmartCloud.Desktop
{
    internal static class ShellFileIcons
    {
        private const uint FileAttributeDirectory = 0x10;
        private const uint FileAttributeNormal = 0x80;
        private const uint ShgfiSmallIcon = 0x1;
        private const uint ShgfiUseFileAttributes = 0x10;
        private const uint ShgfiIcon = 0x100;
        private const uint ShgfiTypeName = 0x400;
        private const int MaxExtensionLength = 32;
        private const int MaxCachedExtensions = 256;
        private static readonly uint FileInfoSize = (uint)Marshal.SizeOf<ShellFileInfo>();
        private static readonly SearchValues<char> InvalidExtensionChars = SearchValues.Create(Path.GetInvalidFileNameChars());

        // Call on the WinUI thread. Do not share XAML image sources across dispatchers.
        [ThreadStatic] private static Dictionary<string, Entry>? extensions;
        [ThreadStatic] private static Entry? genericFile;
        [ThreadStatic] private static Entry? genericFolder;

        private static Entry GenericFile => genericFile ??= new("SmartCloudFile", folder: false);
        private static Entry GenericFolder => genericFolder ??= new("SmartCloudFolder", folder: true);

        internal static ImageSource? GetImage(string name, bool folder, bool large = false) => folder
            ? GenericFolder.GetImage(large)
            : GetEntry(GetExtension(name))?.GetImage(large) ?? GenericFile.GetImage(large);

        internal static string GetTypeName(string name, bool folder)
        {
            if (folder) return GenericFolder.GetTypeName();
            var extension = GetExtension(name);
            if (extension.IsEmpty) return GenericFile.GetTypeName();
            return GetEntry(extension)?.GetTypeName() ?? FormatExtension(extension);
        }

        private static ReadOnlySpan<char> GetExtension(string name)
        {
            var suffix = name.AsSpan();
            if (suffix.Length > MaxExtensionLength) suffix = suffix[^MaxExtensionLength..];
            var extension = Path.GetExtension(suffix);
            return extension.IsEmpty || char.IsWhiteSpace(extension[^1]) || extension.ContainsAny(InvalidExtensionChars)
                ? default
                : extension;
        }

        private static Entry? GetEntry(ReadOnlySpan<char> extension)
        {
            if (extension.IsEmpty) return null;
            var entries = extensions ??= new(StringComparer.OrdinalIgnoreCase);
            if (entries.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(extension, out var entry)) return entry;
            // ponytail: after the cap, use the generic icon instead of letting unique names churn the Shell cache.
            if (entries.Count >= MaxCachedExtensions) return null;
            string key = extension.ToString();
            entry = new(key, folder: false);
            entries.Add(key, entry);
            return entry;
        }

        private static string FormatExtension(ReadOnlySpan<char> extension) => string.Concat(extension[1..], " 文件");

        private sealed class Entry(string path, bool folder)
        {
            private (bool Loaded, ImageSource? Image) smallIcon, largeIcon;
            private string? typeName;

            internal string GetTypeName()
            {
                if (typeName is not null) return typeName;
                var info = default(ShellFileInfo);
                if (Query(ref info, ShgfiTypeName) && !string.IsNullOrWhiteSpace(info.TypeName))
                    return typeName = info.TypeName;
                return typeName = folder ? "文件夹" : path[0] == '.' ? FormatExtension(path.AsSpan()) : "文件";
            }

            internal ImageSource? GetImage(bool large)
            {
                ref var icon = ref (large ? ref largeIcon : ref smallIcon);
                if (icon.Loaded) return icon.Image;
                var info = default(ShellFileInfo);
                try
                {
                    uint flags = ShgfiIcon | (large ? 0u : ShgfiSmallIcon) | (typeName is null ? ShgfiTypeName : 0u);
                    if (Query(ref info, flags))
                    {
                        if (typeName is null && !string.IsNullOrWhiteSpace(info.TypeName)) typeName = info.TypeName;
                        if (info.IconHandle != IntPtr.Zero) icon.Image = CopyImage(info.IconHandle);
                    }
                }
                catch (Exception ex) when (ex is ExternalException or ArgumentException)
                {
                    // A failed icon conversion leaves the caller's generic icon or glyph available.
                }
                finally
                {
                    if (info.IconHandle != IntPtr.Zero) DestroyIcon(info.IconHandle);
                }
                icon.Loaded = true;
                return icon.Image;
            }

            private bool Query(ref ShellFileInfo info, uint flags) =>
                // Only a validated extension or fixed dummy name reaches the Shell, never a cloud path.
                SHGetFileInfoW(path, folder ? FileAttributeDirectory : FileAttributeNormal,
                    ref info, FileInfoSize, ShgfiUseFileAttributes | flags) != 0;
        }

        private static WriteableBitmap CopyImage(IntPtr handle)
        {
            using var icon = Icon.FromHandle(handle); // Non-owning; the caller destroys the HICON.
            using var bitmap = icon.ToBitmap();
            var result = new WriteableBitmap(bitmap.Width, bitmap.Height);
            using Stream pixels = result.PixelBuffer.AsStream();
            var bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var data = bitmap.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                // PArgb is premultiplied BGRA on Windows; respect the source's signed stride.
                var row = new byte[bounds.Width * 4];
                for (int y = 0; y < bounds.Height; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                    pixels.Write(row);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
            result.Invalidate();
            return result;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellFileInfo
        {
            public IntPtr IconHandle;
            public int IconIndex;
            public uint Attributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? DisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string? TypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nuint SHGetFileInfoW(string path, uint attributes, ref ShellFileInfo info, uint size, uint flags);

        [DllImport("user32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr handle);
    }
}
