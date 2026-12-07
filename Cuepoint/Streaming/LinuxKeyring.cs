using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Cuepoint.Streaming;

/// <summary>
/// The streaming password in the Linux user's keyring (GNOME Keyring, KWallet, KeePassXC: whatever answers as the
/// desktop's secret service), through libsecret, under the service "Cuepoint" and the account "Live stream", which
/// Passwords and Keys (Seahorse) shows labelled "Cuepoint live stream". With no keyring running, or no libsecret,
/// it keeps nothing, and the password is asked for again.
/// </summary>
[SupportedOSPlatform("linux")]
sealed unsafe partial class LinuxKeyring(string account = "Live stream") : ISecretStore
{
    const string SECRET = "libsecret-1.so.0";
    const string GLIB = "libglib-2.0.so.0";
    const string SCHEMA_NAME = "app.cuepoint.LiveStream";
    const string LABEL = "Cuepoint live stream";

    /// <summary>
    /// libsecret's SecretSchema: a name, flags, 32 attributes of a name and a type, and room reserved after. Bigger
    /// than it is, to be safe.
    /// </summary>
    const int SCHEMA_SIZE = 1024;

    public bool Save(string secret)
    {
        try
        {
            return With((schema, attributes) =>
            {
                nint error = 0;
                var label = Marshal.StringToCoTaskMemUTF8(LABEL);
                var password = Marshal.StringToCoTaskMemUTF8(secret);
                try
                {
                    var saved = secret_password_storev_sync(schema, attributes, 0, label, password, 0, &error) != 0;
                    if (error != 0)
                        g_error_free(error);
                    return saved;
                }
                finally
                {
                    Marshal.ZeroFreeCoTaskMemUTF8(password);
                    Marshal.FreeCoTaskMem(label);
                }
            });
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    public string? Load()
    {
        try
        {
            return With(string? (schema, attributes) =>
            {
                nint error = 0;
                var found = secret_password_lookupv_sync(schema, attributes, 0, &error);
                if (error != 0)
                    g_error_free(error);
                if (found == 0)
                    return null;
                try
                {
                    return Marshal.PtrToStringUTF8(found);
                }
                finally
                {
                    secret_password_free(found);
                }
            });
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs <paramref name="use"/> with the schema and the attributes that pick out the password, freed afterwards.
    /// </summary>
    T With<T>(Func<nint, nint, T> use)
    {
        var strings = new List<nint>();
        nint Text(string text)
        {
            var pointer = Marshal.StringToCoTaskMemUTF8(text);
            strings.Add(pointer);
            return pointer;
        }

        var schema = Marshal.AllocHGlobal(SCHEMA_SIZE);
        nint attributes = 0;
        try
        {
            new Span<byte>((void*)schema, SCHEMA_SIZE).Clear();
            // { name, flags = none, attributes = { { "service", string }, { "account", string } } }: string is 0.
            *(nint*)schema = Text(SCHEMA_NAME);
            *(nint*)(schema + 16) = Text("service");
            *(nint*)(schema + 32) = Text("account");

            var glib = NativeLibrary.Load(GLIB);
            attributes = g_hash_table_new(NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"));
            g_hash_table_insert(attributes, Text("service"), Text("Cuepoint"));
            g_hash_table_insert(attributes, Text("account"), Text(account));

            return use(schema, attributes);
        }
        finally
        {
            if (attributes != 0)
                g_hash_table_unref(attributes);
            Marshal.FreeHGlobal(schema);
            foreach (var pointer in strings)
                Marshal.FreeCoTaskMem(pointer);
        }
    }

    [LibraryImport(SECRET)]
    private static partial int secret_password_storev_sync(nint schema, nint attributes, nint collection, nint label, nint password, nint cancellable, nint* error);

    [LibraryImport(SECRET)]
    private static partial nint secret_password_lookupv_sync(nint schema, nint attributes, nint cancellable, nint* error);

    [LibraryImport(SECRET)]
    private static partial void secret_password_free(nint password);

    [LibraryImport(GLIB)]
    private static partial nint g_hash_table_new(nint hash, nint equal);

    [LibraryImport(GLIB)]
    private static partial int g_hash_table_insert(nint table, nint key, nint value);

    [LibraryImport(GLIB)]
    private static partial void g_hash_table_unref(nint table);

    [LibraryImport(GLIB)]
    private static partial void g_error_free(nint error);
}
