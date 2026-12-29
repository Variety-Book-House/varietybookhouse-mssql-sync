using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Vbh.Sync.Core;

namespace Vbh.Sync.Service;

/// <summary>DPAPI, machine scope: any account on this PC (including LocalService) can decrypt; other PCs cannot.</summary>
internal sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("VbhProductSync/v1");

    public string Protect(string plaintext)
    {
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(plaintext), Entropy, DataProtectionScope.LocalMachine);
        return Convert.ToBase64String(bytes);
    }

    public string Unprotect(string protectedBase64)
    {
        var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedBase64), Entropy, DataProtectionScope.LocalMachine);
        return Encoding.UTF8.GetString(bytes);
    }
}

/// <summary>Windows Event Log (Application, source VbhProductSync) for warnings and errors. Every call is guarded.</summary>
internal sealed class EventLogSink : ISyncLog
{
    public const string Source = "VbhProductSync";
    private bool _disabled;

    public void Info(string message)
    {
        // Info goes to the text file only.
    }

    public void Warn(string message, Exception? ex = null) => Write(message, ex, EventLogEntryType.Warning, 2000);

    public void Error(string message, Exception? ex = null) => Write(message, ex, EventLogEntryType.Error, 3000);

    private void Write(string message, Exception? ex, EventLogEntryType type, int id)
    {
        if (_disabled) return;
        try
        {
            // The source is created by `install` (needs admin). Without it, writing would try to
            // create it and fail for LocalService, so skip quietly.
            if (!EventLog.SourceExists(Source))
            {
                _disabled = true;
                return;
            }
            var text = ex == null ? message : message + Environment.NewLine + LogFormat.Describe(ex, stack: false);
            if (text.Length > 30000) text = text.Substring(0, 30000);
            EventLog.WriteEntry(Source, text, type, id);
        }
        catch
        {
            _disabled = true;
        }
    }
}
