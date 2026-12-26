using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    // No prompt, attachment names or credentials. An unconfirmed request must block
    // retries even after a process exit or disconnect from the original connection.
    internal sealed record PendingDelivery(Guid Attempt,string Chat,string Thread,DateTimeOffset At,bool Steering);
    private string DeliveryFile(string chat) => Path.Combine(ResumePath + ".pending",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chat))) + ".dat");
    private static byte[] DeliveryPurpose => Encoding.UTF8.GetBytes("Vantage delivery · " + CodexPaths.ProfileName);

    internal PendingDelivery? ReadPendingDelivery(string chat)
    {
        var file = DeliveryFile(chat);
        try
        {
            using var input = new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
            if (input.Length is < 1 or > 8192) throw new InvalidDataException();
            var encrypted = new byte[input.Length];
            input.ReadExactly(encrypted);
            var bytes = ProtectedData.Unprotect(encrypted,DeliveryPurpose,DataProtectionScope.CurrentUser);
            try
            {
                var record = JsonSerializer.Deserialize<PendingDelivery>(bytes);
                if (record?.Chat != chat || record.Attempt == Guid.Empty || string.IsNullOrWhiteSpace(record.Thread))
                    throw new InvalidDataException();
                return record;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or CryptographicException or JsonException)
        {
            return new(Guid.Empty,chat,"",default,false);
        }
    }

    private bool DeliveryBlocked(string chat)
    {
        if (ReadPendingDelivery(chat) is not { } pending) return false;
        ReportStatus(pending.Attempt == Guid.Empty ? "The delivery record is unreadable. Sending paused to prevent a duplicate." :
            "Uncertain delivery. Check the transcript, then use Ctrl+K → Review uncertain delivery.");
        return true;
    }

    private PendingDelivery BeginDelivery(string chat,string thread,bool steering)
    {
        var file = DeliveryFile(chat);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var pending = new PendingDelivery(Guid.NewGuid(),chat,thread,DateTimeOffset.UtcNow,steering);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(pending);
        var temporary = file + "." + pending.Attempt.ToString("N") + ".tmp";
        try
        {
            var encrypted = ProtectedData.Protect(bytes,DeliveryPurpose,DataProtectionScope.CurrentUser);
            using (var output = new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                output.Write(encrypted);
                output.Flush(true);
            }
            File.Move(temporary,file,false);
            return pending;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private bool ResolveDelivery(PendingDelivery? record)
    {
        if (record is null || record.Attempt == Guid.Empty || ReadPendingDelivery(record.Chat) != record) return false;
        try { File.Delete(DeliveryFile(record.Chat)); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { ReportStatus("Could not clear the delivery record. Review before sending again."); return false; }
    }

    internal bool AcknowledgeDelivery(PendingDelivery record)
    {
        if (SelectedSession?.Id != record.Chat || _preparingSends.ContainsKey(record.Chat) ||
            SelectedControl is { Sending:true } or { ActiveTurn:not null } or { Unconfirmed:true })
            return false;
        return ResolveDelivery(record);
    }
}

public partial class MainWindow
{
    private void ReviewUncertainDelivery()
    {
        if (_viewModel.SelectedSession is not { } chat) return;
        if (_viewModel.ReadPendingDelivery(chat.Id) is not { } pending)
        { _viewModel.ReportStatus("No pending delivery for this chat."); return; }
        if (pending.Attempt == Guid.Empty)
        { _viewModel.ReportStatus("Delivery record unreadable. Preserved for recovery. Sending remains paused."); return; }
        if (!Confirm($"{CodexPaths.ProfileName} · {chat.Name}\nThread {pending.Thread}\n" +
            $"{(pending.Steering ? "Steering message" : "Prompt")} · {pending.At.LocalDateTime:G}\n\n" +
            "Delivery was not confirmed. Check the transcript before continuing. Clear this warning only after checking whether the request ran. This does not send or discard your draft.")) return;
        _viewModel.ReportStatus(_viewModel.AcknowledgeDelivery(pending)
            ? "Delivery reviewed. Nothing sent. Check the draft before using Send."
            : "Record changed or still active. Finish or disconnect this chat before clearing.");
    }
}
