using System.Runtime.InteropServices;

namespace ReoWatch.Settings;

/// <summary>Passwort im Schlüsselbund des Desktops (libsecret).</summary>
internal static unsafe partial class Secrets
{
    private const string S = "libsecret-1.so.0", G = "libglib-2.0.so.0";
    [LibraryImport(S, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int secret_password_storev_sync(nint schema, nint attrs, string? collection, string label, string password, nint cancel, out nint error);
    [LibraryImport(S)] private static partial nint secret_password_lookupv_sync(nint schema, nint attrs, nint cancel, out nint error);
    [LibraryImport(S)] private static partial void secret_password_free(nint p);
    [LibraryImport(G)] private static partial nint g_hash_table_new(nint hash, nint equal);
    [LibraryImport(G)] private static partial int g_hash_table_insert(nint t, nint k, nint v);
    [LibraryImport(G)] private static partial void g_hash_table_unref(nint t);
    [LibraryImport(G)] private static partial void g_error_free(nint e);

    private static T WithAttributes<T>(string host, string user, Func<nint, T> action)
    {
        var glib = NativeLibrary.Load(G);
        var table = g_hash_table_new(NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"));
        var strings = new[] { "xdg:schema", "watch.reo.Nvr", "host", host, "user", user }.Select(Marshal.StringToCoTaskMemUTF8).ToArray();
        try
        {
            for (var i = 0; i < strings.Length; i += 2) g_hash_table_insert(table, strings[i], strings[i + 1]);
            return action(table);
        }
        finally
        {
            g_hash_table_unref(table);
            foreach (var s in strings) Marshal.FreeCoTaskMem(s);
        }
    }

    private static void Check(nint error)
    {
        if (error == 0) return;
        var m = Marshal.PtrToStringUTF8(*(nint*)(error + 8));
        g_error_free(error);
        throw new InvalidOperationException("Schlüsselbund: " + m);
    }

    // Blockiert, solange der Desktop ggf. nach dem Entsperren fragt: nie im UI-Thread aufrufen.
    public static void Store(string host, string user, string password) => WithAttributes(host, user, t =>
    {
        secret_password_storev_sync(0, t, null, $"Reo Watch ({host})", password, 0, out var e);
        Check(e);
        return 0;
    });

    public static string? Load(string host, string user) => WithAttributes(host, user, t =>
    {
        var p = secret_password_lookupv_sync(0, t, 0, out var e);
        Check(e);
        if (p == 0) return null;
        var s = Marshal.PtrToStringUTF8(p);
        secret_password_free(p);
        return s;
    });
}
