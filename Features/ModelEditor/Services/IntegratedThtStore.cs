using System.IO;
using System.Security.Cryptography;
using JBZUniversalTester.ModelEditor.Models;

namespace JBZUniversalTester.ModelEditor.Services;

/// <summary>Native THT editing only; no MODEL conversion or hardware ownership.</summary>
public static class IntegratedThtStore
{
    private static readonly object Gate = new();
    public static string Fingerprint(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    public static string Archive(string path, string? expectedHash)
    {
        lock (Gate)
        {
            path = Path.GetFullPath(path);
            if (!path.EndsWith(".tht", StringComparison.OrdinalIgnoreCase) ||
                expectedHash is null || Fingerprint(path) != expectedHash)
                throw new IOException("THT đã thay đổi hoặc chưa được mở. Hãy mở lại file trước khi xóa.");
            string backups = Path.Combine(Path.GetDirectoryName(path)!, "ThtBackups");
            Directory.CreateDirectory(backups);
            string archived = Path.Combine(backups, $"{Path.GetFileNameWithoutExtension(path)}.deleted.{DateTime.Now:yyyyMMdd_HHmmss_fff}.{Guid.NewGuid():N}.tht");
            File.Move(path, archived);
            try { if (File.Exists(path + ".leak.json")) File.Move(path + ".leak.json", archived + ".leak.json"); }
            catch { File.Move(archived, path); throw; }
            return archived;
        }
    }

    internal static void ValidateCopyTarget(string source, string target)
    {
        target = Path.GetFullPath(target);
        if (!Path.GetExtension(target).Equals(".tht", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(target)))
            throw new ValidationException("Nhập tên mới cho file có đuôi .tht.");
        if (target.Equals(Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("Tên bản sao phải khác tên file gốc trong cùng thư mục.");
        string layout = LeakLayoutService.LayoutPath(target);
        if (File.Exists(target) || Directory.Exists(target) || File.Exists(layout) || Directory.Exists(layout))
            throw new ValidationException("Tên này đã có file THT hoặc cấu hình Leak. Hãy chọn tên khác.");
    }

    public static ModelDocument SaveCopy(ModelDocument document, string target, string? sourceHash) =>
        SaveCore(document, target, sourceHash, copy: true);

    public static ModelDocument Save(ModelDocument document, string target, string? expectedHash) =>
        SaveCore(document, target, expectedHash, copy: false);

    private static ModelDocument SaveCore(ModelDocument document, string target, string? expectedHash, bool copy)
    {
        lock (Gate)
        {
            target = Path.GetFullPath(target);
            if (copy)
            {
                string source = document.SourcePath ?? throw new ValidationException("Hãy mở file THT cần sao chép.");
                ValidateCopyTarget(source, target);
                if (expectedHash is null || !File.Exists(source) || Fingerprint(source) != expectedHash)
                    throw new ValidationException("File THT gốc đã thay đổi hoặc bị di chuyển. Hãy mở lại trước khi sao chép.");
            }
            if (!target.EndsWith(".tht", StringComparison.OrdinalIgnoreCase)) throw new IOException("Chỉ lưu định dạng THT.");
            string directory = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(directory);
            string staging = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp.tht");
            string sidecar = target + ".leak.json";
            // A copy always uses non-overwriting moves, including when another
            // process creates the destination after the name dialog closes.
            byte[]? original = !copy && File.Exists(target) ? File.ReadAllBytes(target) : null;
            byte[]? originalLeak = !copy && File.Exists(sidecar) ? File.ReadAllBytes(sidecar) : null;
            if (!copy && expectedHash is not null && (original is null || !Convert.ToHexString(SHA256.HashData(original)).Equals(expectedHash, StringComparison.Ordinal)))
                throw new IOException("THT đã thay đổi sau khi mở. Hãy mở lại file trước khi lưu.");
            bool replaced = false;
            try
            {
                ThtFileService.Save(document, staging);
                ThtFileService.VerifyExport(staging);
                var parsed = new JBZUniversalTester.Services.ThtModelParser().Load(staging);
                if (parsed.MaxIo > JBZUniversalTester.Models.BoardCapacity.MaxGlobalIo)
                    throw new IOException("THT có IO vượt phạm vi hỗ trợ của UniversalTester.");
                if (File.Exists(staging + ".leak.json"))
                    _ = JBZUniversalTester.Services.ModelLeakLayoutService.Apply(staging, new());
                if ((original is null && File.Exists(target)) ||
                    (original is not null && (!File.Exists(target) || !File.ReadAllBytes(target).SequenceEqual(original))))
                    throw new IOException("THT vừa thay đổi bởi chương trình khác. Giữ nguyên file và mở lại.");
                if ((originalLeak is null && File.Exists(sidecar)) ||
                    (originalLeak is not null && (!File.Exists(sidecar) || !File.ReadAllBytes(sidecar).SequenceEqual(originalLeak))))
                    throw new IOException("Cấu hình Leak vừa thay đổi. Hãy mở lại đúng cặp THT và Leak.");
                string backups = Path.Combine(directory, "ThtBackups");
                Directory.CreateDirectory(backups);
                string backup = Path.Combine(backups, $"{Path.GetFileNameWithoutExtension(target)}.{DateTime.Now:yyyyMMdd_HHmmss_fff}.{Guid.NewGuid():N}.tht");
                if (original is null) File.Move(staging, target);
                else File.Replace(staging, target, backup);
                replaced = true;
                bool wroteLayout = false;
                try
                {
                    if (File.Exists(staging + ".leak.json"))
                    {
                        if (originalLeak is null) File.Move(staging + ".leak.json", sidecar);
                        else File.Replace(staging + ".leak.json", sidecar, backup + ".leak.json");
                        wroteLayout = true;
                    }
                    var saved = ThtFileService.Load(target);
                    JBZUniversalTester.Services.ThtBackupCleanupService.Current.TrackSavedFile(target);
                    return saved;
                }
                catch
                {
                    if (original is null) File.Delete(target);
                    else { File.WriteAllBytes(staging, original); File.Replace(staging, target, null); }
                    if (wroteLayout)
                    {
                        if (originalLeak is null) File.Delete(sidecar);
                        else if (!File.ReadAllBytes(sidecar).SequenceEqual(originalLeak))
                        { File.WriteAllBytes(staging + ".leak.json", originalLeak); File.Replace(staging + ".leak.json", sidecar, null); }
                    }
                    throw;
                }
            }
            catch (Exception ex)
            {
                JBZUniversalTester.Services.AsyncFileLogService.Current.Error($"THT EDIT save failed: {target}; replaced={replaced}; {ex}");
                throw;
            }
            finally
            {
                if (File.Exists(staging)) File.Delete(staging);
                if (File.Exists(staging + ".leak.json")) File.Delete(staging + ".leak.json");
            }
        }
    }
}
