#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace Playwarden.Tools
{
    /// <summary>A key of PlayerPrefs with its value.</summary>
    internal sealed class SavePref
    {
        // The values of Type.
        public const string Int = "int";
        public const string Float = "float";
        public const string String = "string";

        public string Key { get; set; } = "";

        public string Type { get; set; } = "";

        /// <summary>An int, a float or a string, as <see cref="Type"/> says.</summary>
        public object Value { get; set; } = "";

        /// <summary>True when only the beginning of a text is given; left out otherwise.</summary>
        public bool? Truncated { get; set; }
    }

    /// <summary>The keys of the game. Main thread only.</summary>
    internal interface IPrefsStore
    {
        /// <param name="complete">False when there may be keys that are not in the list: this system cannot list them, or a name was not understood.</param>
        /// <returns>The keys that the store can list, in any order.</returns>
        List<SavePref> List(out bool complete);

        /// <returns>Null when there is no such key.</returns>
        SavePref? Get(string key);

        /// <summary>Adds the key, or gives it another value and type.</summary>
        void Set(SavePref pref);

        /// <summary>Does nothing when there is no such key.</summary>
        void Delete(string key);

        /// <summary>Deletes also the keys that cannot be listed.</summary>
        void DeleteAll();

        /// <summary>Puts on the disk what was set and deleted; a key that is not there yet may be missing in the list.</summary>
        void Save();
    }

    /// <summary>The PlayerPrefs of the game in the editor.</summary>
    internal static class SavePrefs
    {
        private static readonly IPrefsStore Real = new EditorPrefsStore();

        /// <summary>Other keys in the place of the real ones; for tests.</summary>
        internal static IPrefsStore? Override { get; set; }

        public static IPrefsStore Store => Override ?? Real;
    }

    /// <summary>
    /// The real PlayerPrefs. Unity gives a value only by its key, so the names come from the registry of Windows, and the values and
    /// their types from PlayerPrefs itself: the registry may be older than what the game has set, and its format is not documented.
    /// </summary>
    internal sealed class EditorPrefsStore : IPrefsStore
    {
        public List<SavePref> List(out bool complete)
        {
            var found = new List<SavePref>();
            if (Application.platform != RuntimePlatform.WindowsEditor)
            {
                complete = false;
                return found;
            }

            var keys = RegistryPrefs.Keys(Application.companyName, Application.productName, out var unread);
            foreach (var key in keys)
            {
                if (Get(key) is { } pref)
                {
                    found.Add(pref);
                }
                else if (PlayerPrefs.HasKey(key))
                {
                    unread++;
                }
            }

            if (unread > 0)
            {
                ToolLog.Trace($"PlayerPrefs: {unread} entries of the registry are not understood, the list of {found.Count} keys is not complete");
            }

            complete = unread == 0;
            return found;
        }

        public SavePref? Get(string key)
        {
            if (!PlayerPrefs.HasKey(key))
            {
                return null;
            }

            // A value of another type gives the default, so a value that does not follow the default has the type that is asked for.
            var number = PlayerPrefs.GetInt(key, 0);
            if (number == PlayerPrefs.GetInt(key, 1))
            {
                return new SavePref { Key = key, Type = SavePref.Int, Value = number };
            }

            var real = PlayerPrefs.GetFloat(key, 0f);
            // Equals and not ==: NaN is a value too.
            if (real.Equals(PlayerPrefs.GetFloat(key, 1f)))
            {
                return new SavePref { Key = key, Type = SavePref.Float, Value = real };
            }

            var text = PlayerPrefs.GetString(key, "0");
            return text == PlayerPrefs.GetString(key, "1") ? new SavePref { Key = key, Type = SavePref.String, Value = text } : null;
        }

        public void Set(SavePref pref)
        {
            switch (pref.Type)
            {
                case SavePref.Int:
                    PlayerPrefs.SetInt(pref.Key, (int)pref.Value);
                    break;
                case SavePref.Float:
                    PlayerPrefs.SetFloat(pref.Key, (float)pref.Value);
                    break;
                case SavePref.String:
                    PlayerPrefs.SetString(pref.Key, (string)pref.Value);
                    break;
                default:
                    throw new ArgumentException($"PlayerPrefs have no type '{pref.Type}'.", nameof(pref));
            }
        }

        public void Delete(string key)
        {
            PlayerPrefs.DeleteKey(key);
        }

        public void DeleteAll()
        {
            PlayerPrefs.DeleteAll();
        }

        public void Save()
        {
            PlayerPrefs.Save();
        }
    }

    /// <summary>
    /// The names of PlayerPrefs in the registry of Windows, HKEY_CURRENT_USER\Software\Unity\UnityEditor\(company)\(product). A name is the key, "_h" and
    /// the hash of the bytes of the key in UTF-8. Called through P/Invoke: a project may compile editor code without Microsoft.Win32.Registry.
    /// </summary>
    internal static class RegistryPrefs
    {
        private const int NoFile = 2;
        private const int NoMoreItems = 259;
        private const int QueryValue = 1;

        private const int MoreData = 234;

        // A name in the registry has at most 16383 characters.
        private const int MaxName = 16384;

        // RegEnumValueA answers with MoreData to any name when the buffer is of 64 KB.
        private const int MaxNameBytes = 32767;

        private static readonly IntPtr CurrentUser = new IntPtr(unchecked((int)0x80000001));
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        /// <param name="unread">How many entries are there whose key is not known; at least 1 when the registry cannot be read.</param>
        public static List<string> Keys(string company, string product, out int unread)
        {
            unread = 0;
            var keys = new List<string>();
            var error = RegOpenKeyExW(CurrentUser, $@"Software\Unity\UnityEditor\{company}\{product}", 0, QueryValue, out var folder);
            if (error == NoFile)
            {
                return keys;
            }

            if (error != 0)
            {
                ToolLog.Trace($"PlayerPrefs: the registry cannot be opened, error {error}");
                unread = 1;
                return keys;
            }

            try
            {
                var wide = new byte[MaxName * 2];
                var narrow = new byte[MaxNameBytes];
                for (var i = 0; ; i++)
                {
                    var wideLength = MaxName;
                    error = RegEnumValueW(folder, i, wide, ref wideLength, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (error == NoMoreItems)
                    {
                        break;
                    }

                    var narrowLength = narrow.Length;
                    if (error == 0)
                    {
                        error = RegEnumValueA(folder, i, narrow, ref narrowLength, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    }

                    if (error == MoreData)
                    {
                        unread++;
                        continue;
                    }

                    if (error != 0)
                    {
                        ToolLog.Trace($"PlayerPrefs: the registry cannot be read from entry {i}, error {error}");
                        unread++;
                        break;
                    }

                    var bytes = new byte[narrowLength];
                    Array.Copy(narrow, bytes, narrowLength);
                    if (KeyOf(Encoding.Unicode.GetString(wide, 0, wideLength * 2), bytes) is { } key)
                    {
                        keys.Add(key);
                    }
                    else
                    {
                        unread++;
                    }
                }
            }
            finally
            {
                RegCloseKey(folder);
            }

            return keys;
        }

        /// <summary>
        /// Letters outside ASCII can be in a name in two ways: as they are, or as the bytes of UTF-8 that Windows has taken for the code page of the
        /// system. The hash tells which one it is.
        /// </summary>
        /// <param name="name">The name in the registry.</param>
        /// <param name="bytes">The same name in the code page of the system.</param>
        /// <returns>Null when the name is not one that PlayerPrefs gives.</returns>
        internal static string? KeyOf(string name, byte[] bytes)
        {
            var end = name.LastIndexOf("_h", StringComparison.Ordinal);
            if (end < 0 || !uint.TryParse(name.Substring(end + 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hash))
            {
                return null;
            }

            var length = bytes.Length - (name.Length - end);
            if (length >= 0 && Hash(bytes, length) == hash)
            {
                try
                {
                    return Utf8.GetString(bytes, 0, length);
                }
                catch (DecoderFallbackException)
                {
                    // Not UTF-8: the name may still be there as it is.
                }
            }

            var key = name.Substring(0, end);
            var plain = Encoding.UTF8.GetBytes(key);
            return Hash(plain, plain.Length) == hash ? key : null;
        }

        /// <summary>The hash that PlayerPrefs puts into a name.</summary>
        internal static uint Hash(byte[] bytes, int length)
        {
            var hash = 5381u;
            for (var i = 0; i < length; i++)
            {
                // The bytes have a sign, as a char of C++ has: this matters for letters outside ASCII.
                hash = unchecked((hash * 33) ^ (uint)(sbyte)bytes[i]);
            }

            return hash;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegOpenKeyExW(IntPtr key, string path, int options, int access, out IntPtr opened);

        // The length is in characters, and each of them takes two bytes.
        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern int RegEnumValueW(
            IntPtr key, int index, [Out] byte[] name, ref int length, IntPtr reserved, IntPtr type, IntPtr data, IntPtr size);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern int RegEnumValueA(
            IntPtr key, int index, [Out] byte[] name, ref int length, IntPtr reserved, IntPtr type, IntPtr data, IntPtr size);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern int RegCloseKey(IntPtr key);
    }
}
