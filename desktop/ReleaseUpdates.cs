using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

internal static class ReleaseUpdates
{
    private const string UpgradeCode = "{90E37E9A-5A73-4059-B787-04890D01CFCB}";

    internal sealed class Candidate
    {
        internal string FilePath;
        internal Version Version;
        internal long InstallerAsset;
        internal long ChecksumAsset;
    }

    internal static Candidate Find(string directory, Version installed, out int skipped)
    {
        Candidate latest = null;
        skipped = 0;
        foreach (string file in Directory.EnumerateFiles(directory, "SignalLoop-*-Setup.msi"))
        {
            try
            {
                var candidate = Validate(file);
                if (candidate.Version > installed && (latest == null || candidate.Version > latest.Version))
                    latest = candidate;
            }
            catch (InvalidDataException) { skipped++; }
            catch (IOException) { skipped++; }
            catch (UnauthorizedAccessException) { skipped++; }
            catch (COMException) { skipped++; }
            catch (TargetInvocationException) { skipped++; }
        }
        return latest;
    }

    internal static Candidate Validate(string file)
    {
        if (!string.Equals(Path.GetExtension(file), ".msi", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select a Signal Loop MSI installer.");
        string sidecar = file + ".sha256";
        if (!File.Exists(sidecar))
            throw new FileNotFoundException("Keep the installer and its matching .sha256 file in the same folder.");
        string expected = File.ReadAllText(sidecar).Trim().Split(' ', '\t')[0];
        string digest;
        using (var hash = SHA256.Create())
        using (var input = File.OpenRead(file))
            digest = BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "");
        if (!string.Equals(expected, digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The installer does not match its SHA-256 file.");

        Version version;
        object installer = null, database = null;
        try
        {
            installer = Activator.CreateInstance(Type.GetTypeFromProgID("WindowsInstaller.Installer", true));
            database = Invoke(installer, "OpenDatabase", BindingFlags.InvokeMethod, file, 0);
            if (!string.Equals(ReadProperty(database, "UpgradeCode"), UpgradeCode, StringComparison.OrdinalIgnoreCase) ||
                !Version.TryParse(ReadProperty(database, "ProductVersion"), out version))
                throw new InvalidDataException("This file is not a Signal Loop installer.");
        }
        finally { ReleaseCom(database); ReleaseCom(installer); }
        return new Candidate { FilePath = file, Version = version };
    }

    private static string ReadProperty(object database, string property)
    {
        object view = null, row = null;
        try
        {
            view = Invoke(database, "OpenView", BindingFlags.InvokeMethod,
                "SELECT `Value` FROM `Property` WHERE `Property`='" + property + "'");
            Invoke(view, "Execute", BindingFlags.InvokeMethod);
            row = Invoke(view, "Fetch", BindingFlags.InvokeMethod);
            return row == null ? "" : (string)Invoke(row, "StringData", BindingFlags.GetProperty, 1);
        }
        finally { ReleaseCom(row); ReleaseCom(view); }
    }

    private static object Invoke(object instance, string member, BindingFlags flags, params object[] arguments)
    {
        return instance.GetType().InvokeMember(member, flags, null, instance, arguments);
    }

    private static void ReleaseCom(object instance)
    {
        if (instance != null) Marshal.FinalReleaseComObject(instance);
    }
}
