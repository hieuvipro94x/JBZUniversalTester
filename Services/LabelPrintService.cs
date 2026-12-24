using System.IO;
using System.IO.Ports;
using System.Runtime.InteropServices;
using System.Text;
using System.Diagnostics;
using JBZUniversalTester.Models;

namespace JBZUniversalTester.Services;

public sealed class LabelPrintService : IAsyncDisposable
{
    private readonly SemaphoreSlim _printGate = new(1, 1);
    private SerialPort? _printerPort;
    private string _connectedPort = string.Empty;
    private int _connectedBaudRate;
    private readonly BcwSerialStore _bcwSerials;
    private readonly Func<DateTime> _localClock;
    private readonly Action<SerialPort> _closePort;
    private readonly Action<string, byte[]> _sendWindows;
    private readonly Action<string> _validateWindows;
    private string _connectedWindowsPrinter = string.Empty;
    public LabelPrintService(BcwSerialStore? bcwSerials = null, Func<DateTime>? localClock = null,
        Action<SerialPort>? closePort = null, Action<string, byte[]>? sendWindows = null,
        Action<string>? validateWindows = null)
    {
        _bcwSerials = bcwSerials ?? new BcwSerialStore();
        _localClock = localClock ?? (() => DateTime.Now);
        _closePort = closePort ?? CloseAndDisposePort;
        _sendWindows = sendWindows ?? RawPrinter.Send;
        _validateWindows = validateWindows ?? RawPrinter.Validate;
    }

    public bool IsConnected => _printerPort?.IsOpen == true || !string.IsNullOrEmpty(_connectedWindowsPrinter);

    public string ConnectedPort => _printerPort?.IsOpen == true ? _connectedPort : _connectedWindowsPrinter;

    public async Task<LabelPrinterConnectionResult> ConnectAsync(
        LabelSettings settings,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string portName = settings.PrinterCom?.Trim() ?? string.Empty;
        int baudRate = settings.BaudRate, writeTimeoutMs = settings.WriteTimeoutMs;
        string encodingName = settings.EncodingName;
        string windowsPrinter = settings.PrinterName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(portName) && string.IsNullOrWhiteSpace(windowsPrinter))
            return new LabelPrinterConnectionResult(false, "Chưa chọn máy in COM hoặc Windows USB.");

        await _printGate.WaitAsync(ct);
        try
        {
            if (string.IsNullOrWhiteSpace(portName))
            {
                await ClosePrinterPortAsync();
                await Task.Run(() => _validateWindows(windowsPrinter), ct);
                ct.ThrowIfCancellationRequested();
                _connectedWindowsPrinter = windowsPrinter;
                return new LabelPrinterConnectionResult(true,
                    $"WINDOWS USB: {windowsPrinter} • Hàng đợi sẵn sàng; chưa xác nhận tem vật lý");
            }
            await EnsureComConnectedAsync(
                portName,
                baudRate,
                writeTimeoutMs,
                encodingName,
                ct);
            return new LabelPrinterConnectionResult(
                true,
                $"ĐÃ KẾT NỐI {portName} - {baudRate} baud");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await ClosePrinterPortAsync();
            AsyncFileLogService.Current.Error(
                $"Label printer connection failed on {portName}: {ex}");
            return new LabelPrinterConnectionResult(
                false,
                "Không mở được máy in. Kiểm tra cáp, driver, hàng đợi Windows hoặc cổng COM đã chọn.");
        }
        finally
        {
            _printGate.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        await _printGate.WaitAsync(ct);
        try
        {
            await ClosePrinterPortAsync();
        }
        finally
        {
            _printGate.Release();
        }
    }

    public async Task<LabelPrintRequest> CaptureProductionRequestAsync(LabelPrintRequest request, CancellationToken ct = default)
    {
        if (request.Profile.Id != LabelSettings.BcwTemplate) return request;
        // SQLite owns reservation serialization. Never wait for a slow physical
        // printer before capturing the next product's PASS history.
        return (await Task.Run(() => _bcwSerials.Prepare(request, request.Data.TestedAt,
            explicitReprint: false, productionCapture: true), ct)).Request;
    }

    public async Task<LabelPrintTransportResult> PrintPassLabelAsync(
        LabelPrintRequest request,
        CancellationToken ct = default,
        bool explicitReprint = false,
        Func<LabelPrintRequest, Task>? beforeBcwSend = null,
        bool productionSnapshot = false)
    {
        ArgumentNullException.ThrowIfNull(request);

        await _printGate.WaitAsync(ct);
        try
        {
            if (request.Profile.Id == LabelSettings.BcwTemplate)
            {
                ct.ThrowIfCancellationRequested();
                var prepared = await Task.Run(() => _bcwSerials.Prepare(request, request.BatchPrintDate ?? _localClock(), explicitReprint,
                    productionCapture: productionSnapshot), ct);
                request = prepared.Request;
                if (prepared.AlreadySent)
                    return new LabelPrintTransportResult(true, "BCW đã gửi trước đó; chặn gửi trùng tự động.") { EffectiveRequest = request };
                try
                {
                    if (beforeBcwSend is not null) await beforeBcwSend(request);
                    await Task.Run(() => _bcwSerials.Outcome(request.CycleId, "Sending", "Physical print ACK unavailable"));
                    LabelPrintTransportResult result = await PrintSerializedAsync(request, ct, productionSnapshot);
                    result = result with { Message = result.Message + $" BCW QR={request.Data.Barcode}; physical print ACK unavailable." };
                    await Task.Run(() => _bcwSerials.Outcome(request.CycleId, result.Printed ? "Sent" : "Failed", result.Message));
                    return result with { EffectiveRequest = request };
                }
                catch (Exception ex)
                {
                    await Task.Run(() => _bcwSerials.Outcome(request.CycleId, "Failed", ex.Message + "; physical print uncertain"));
                    throw;
                }
            }
            return await PrintSerializedAsync(request, ct, productionSnapshot);
        }
        finally
        {
            _printGate.Release();
        }
    }

    private async Task<LabelPrintTransportResult> PrintSerializedAsync(
        LabelPrintRequest request,
        CancellationToken ct,
        bool productionPrinterOnly = false)
    {
        if (productionPrinterOnly && string.IsNullOrWhiteSpace(request.PrinterCom) &&
            string.IsNullOrWhiteSpace(request.PrinterName))
            return new LabelPrintTransportResult(false, "Production payload saved; COM or Windows printer is not selected.");
        string transport = ResolveTransportName(request, productionPrinterOnly);
        AsyncFileLogService.Current.Application(
            $"[LABEL] Product={request.Data.PartNumber} Profile={request.Profile.Id} " +
            $"Template={TemplateSource(request)} Transport={transport} COM={request.PrinterCom} Windows={request.PrinterName} " +
            $"Copies={request.Copies} CycleId={request.CycleId}");
        Encoding encoding = ResolveEncoding(request.Profile.EncodingName);
        byte[] payload = EncodeStrict(request.Payload, encoding);

        if (!productionPrinterOnly && request.Profile.Mode == LabelPrintMode.ExternalHelper &&
            (string.IsNullOrWhiteSpace(request.PrinterName) || !string.IsNullOrWhiteSpace(request.PrinterCom)))
            return await PrintWithExternalHelperAsync(request, payload, ct);

        if (!string.IsNullOrWhiteSpace(request.PrinterCom))
        {
            await EnsureComConnectedAsync(
                request.PrinterCom.Trim(),
                request.BaudRate,
                request.WriteTimeoutMs,
                request.Profile.EncodingName,
                ct);
            ct.ThrowIfCancellationRequested();
            await WriteToConnectedComAsync(payload, request.Copies, ct);
            return new LabelPrintTransportResult(
                true,
                $"Sent {request.Copies} label job(s) via {request.PrinterCom}; no printer ACK is available.");
        }

        if (!string.IsNullOrWhiteSpace(request.PrinterName))
        {
            await ClosePrinterPortAsync();
            await Task.Run(() =>
            {
                for (int i = 0; i < request.Copies; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    _sendWindows(request.PrinterName.Trim(), payload);
                }
            }, ct);
            _connectedWindowsPrinter = request.PrinterName.Trim();
            return new LabelPrintTransportResult(
                true,
                $"Sent {request.Copies} label job(s) via Windows printer '{request.PrinterName}'; no physical print ACK is available.");
        }

        if (!string.IsNullOrWhiteSpace(request.RawDestination))
        {
            await PrintToRawDestinationAsync(request.RawDestination, payload, request.Copies, ct);
            return new LabelPrintTransportResult(
                true,
                $"Sent {request.Copies} label job(s) via raw destination '{request.RawDestination}'; no physical print ACK is available.");
        }

        return new LabelPrintTransportResult(
            false,
            "No printer transport configured.");
    }

    private async Task EnsureComConnectedAsync(
        string portName,
        int baudRate,
        int writeTimeoutMs,
        string encodingName,
        CancellationToken ct)
    {
        if (_printerPort?.IsOpen == true &&
            string.Equals(_connectedPort, portName, StringComparison.OrdinalIgnoreCase) &&
            _connectedBaudRate == baudRate)
            return;

        await ClosePrinterPortAsync();
        Encoding encoding = ResolveEncoding(encodingName);
        var port = new SerialPort(
            portName,
            baudRate,
            Parity.None,
            8,
            StopBits.One)
        {
            Handshake = Handshake.None,
            Encoding = encoding,
            WriteTimeout = Math.Max(1, writeTimeoutMs),
            DtrEnable = false,
            RtsEnable = false
        };

        try
        {
            await Task.Run(port.Open, ct);
            ct.ThrowIfCancellationRequested();
            _printerPort = port;
            _connectedPort = portName;
            _connectedBaudRate = baudRate;
            AsyncFileLogService.Current.Application(
                $"[LABEL] Printer connected COM={portName} Baud={baudRate}");
        }
        catch
        {
            await Task.Run(port.Dispose);
            throw;
        }
    }

    private async Task WriteToConnectedComAsync(byte[] payload, int copies, CancellationToken ct)
    {
        SerialPort port = _printerPort is { IsOpen: true }
            ? _printerPort
            : throw new InvalidOperationException("Kết nối COM máy in chưa sẵn sàng.");

        try
        {
            for (int i = 0; i < copies; i++)
            {
                ct.ThrowIfCancellationRequested();
                await port.BaseStream.WriteAsync(payload, ct);
                await port.BaseStream.FlushAsync(ct);
            }
        }
        catch
        {
            await ClosePrinterPortAsync();
            throw;
        }
    }

    private async Task ClosePrinterPortAsync()
    {
        _connectedWindowsPrinter = string.Empty;
        SerialPort? port = _printerPort;
        string oldPortName = _connectedPort;
        int oldBaudRate = _connectedBaudRate;
        _printerPort = null;
        _connectedPort = string.Empty;
        _connectedBaudRate = 0;
        if (port is null)
            return;

        // Driver Close/Dispose can block for seconds. The caller retains the
        // print gate until cleanup finishes, so no new session can overlap it.
        try { await Task.Run(() => _closePort(port)).ConfigureAwait(false); }
        catch
        {
            // Keep ownership if the driver failed to dispose. The next attempt
            // must retry this cleanup before it can open any replacement port.
            _printerPort = port;
            _connectedPort = oldPortName;
            _connectedBaudRate = oldBaudRate;
            throw;
        }
    }

    private static void CloseAndDisposePort(SerialPort port)
    {
        try { port.Close(); }
        catch (Exception ex) { AsyncFileLogService.Current.Error($"Label COM close failed: {ex.Message}"); }
        try { port.Dispose(); }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"Label COM dispose failed: {ex.Message}");
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _printGate.WaitAsync();
        try
        {
            await ClosePrinterPortAsync();
        }
        finally
        {
            _printGate.Release();
            _printGate.Dispose();
        }
    }

    private static async Task PrintToRawDestinationAsync(
        string destination,
        byte[] payload,
        int copies,
        CancellationToken ct)
    {
        for (int i = 0; i < copies; i++)
        {
            await using var stream = new FileStream(
                destination.Trim(),
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.Read,
                4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            await stream.WriteAsync(payload, ct);
            await stream.FlushAsync(ct);
        }
    }

    private static async Task<LabelPrintTransportResult> PrintWithExternalHelperAsync(
        LabelPrintRequest request,
        byte[] payload,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ExternalHelperPath) ||
            !File.Exists(request.ExternalHelperPath))
            return new LabelPrintTransportResult(false, $"External label helper not found: {request.ExternalHelperPath}");

        string helperDirectory = Path.GetDirectoryName(request.ExternalHelperPath)!;
        string printFile = string.IsNullOrWhiteSpace(request.ExternalPrintFile)
            ? Path.Combine(helperDirectory, "print.txt")
            : Path.GetFullPath(Path.IsPathRooted(request.ExternalPrintFile)
                ? request.ExternalPrintFile
                : Path.Combine(helperDirectory, request.ExternalPrintFile));
        await File.WriteAllBytesAsync(printFile, payload, ct);

        string arguments = (request.ExternalHelperArgument ?? string.Empty)
            .Replace("{PRINT_FILE}", printFile, StringComparison.Ordinal);
        for (int copy = 0; copy < request.Copies; copy++)
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = request.ExternalHelperPath,
                    Arguments = arguments,
                    WorkingDirectory = helperDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            if (!process.Start())
                return new LabelPrintTransportResult(false, "External label helper did not start.");

            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0)
                return new LabelPrintTransportResult(false, $"External label helper exited with code {process.ExitCode}.");
        }

        return new LabelPrintTransportResult(true, $"External helper accepted the label job; no physical print ACK is available. Print file: {printFile}");
    }

    private static string ResolveTransportName(LabelPrintRequest request, bool productionPrinterOnly) =>
        !productionPrinterOnly && request.Profile.Mode == LabelPrintMode.ExternalHelper &&
            (string.IsNullOrWhiteSpace(request.PrinterName) || !string.IsNullOrWhiteSpace(request.PrinterCom)) ? "ExternalHelper" :
        !string.IsNullOrWhiteSpace(request.PrinterCom) ? "COM" :
        !string.IsNullOrWhiteSpace(request.PrinterName) ? "WindowsRAW" :
        !string.IsNullOrWhiteSpace(request.RawDestination) ? "RawDestination" :
        "Unconfigured";

    private static string TemplateSource(LabelPrintRequest request) =>
        string.IsNullOrWhiteSpace(request.Profile.TemplatePath)
            ? "THT_EMBEDDED"
            : request.Profile.TemplatePath;

    private static Encoding ResolveEncoding(string encodingName)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            return Encoding.GetEncoding(
                string.IsNullOrWhiteSpace(encodingName) ? "us-ascii" : encodingName,
                EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException($"Unsupported label encoding '{encodingName}'.", ex);
        }
    }

    private static byte[] EncodeStrict(string payload, Encoding encoding)
    {
        try
        {
            return encoding.GetBytes(payload);
        }
        catch (EncoderFallbackException ex)
        {
            throw new InvalidDataException(
                $"Label payload contains characters unsupported by encoding '{encoding.WebName}'.", ex);
        }
    }

    private static class RawPrinter
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private sealed class DocInfo1
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string pDocName = "JBZ Label";
            [MarshalAs(UnmanagedType.LPWStr)] public string? pOutputFile;
            [MarshalAs(UnmanagedType.LPWStr)] public string pDataType = "RAW";
        }

        [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

        [DllImport("winspool.drv", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ClosePrinter(IntPtr hPrinter);

        [DllImport("winspool.drv", EntryPoint = "StartDocPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern int StartDocPrinter(IntPtr hPrinter, int level, [In] DocInfo1 di);

        [DllImport("winspool.drv", SetLastError = true)]
        private static extern bool EndDocPrinter(IntPtr hPrinter);

        [DllImport("winspool.drv", SetLastError = true)]
        private static extern bool StartPagePrinter(IntPtr hPrinter);

        [DllImport("winspool.drv", SetLastError = true)]
        private static extern bool EndPagePrinter(IntPtr hPrinter);

        [DllImport("winspool.drv", SetLastError = true)]
        private static extern bool WritePrinter(IntPtr hPrinter, IntPtr pBytes, int dwCount, out int dwWritten);

        [DllImport("winspool.drv", SetLastError = true)]
        private static extern bool AbortPrinter(IntPtr hPrinter);

        public static void Validate(string printerName)
        {
            if (!OpenPrinter(printerName, out IntPtr printer, IntPtr.Zero))
                throw new InvalidOperationException($"Không mở được máy in Windows '{printerName}'. Win32={Marshal.GetLastWin32Error()}");
            ClosePrinter(printer);
        }

        public static void Send(string printerName, byte[] bytes)
        {
            if (!OpenPrinter(printerName, out IntPtr printer, IntPtr.Zero))
                throw new InvalidOperationException($"Cannot open Windows printer '{printerName}'. Win32={Marshal.GetLastWin32Error()}");

            IntPtr unmanaged = IntPtr.Zero;
            bool documentStarted = false;
            try
            {
                if (StartDocPrinter(printer, 1, new DocInfo1()) == 0)
                    throw new InvalidOperationException($"StartDocPrinter failed. Win32={Marshal.GetLastWin32Error()}");
                documentStarted = true;
                if (!StartPagePrinter(printer))
                    throw new InvalidOperationException($"StartPagePrinter failed. Win32={Marshal.GetLastWin32Error()}");
                unmanaged = Marshal.AllocCoTaskMem(bytes.Length);
                Marshal.Copy(bytes, 0, unmanaged, bytes.Length);
                if (!WritePrinter(printer, unmanaged, bytes.Length, out int written) || written != bytes.Length)
                    throw new InvalidOperationException($"WritePrinter failed. Win32={Marshal.GetLastWin32Error()}");
                if (!EndPagePrinter(printer))
                    throw new InvalidOperationException($"EndPagePrinter failed. Win32={Marshal.GetLastWin32Error()}");
                if (!EndDocPrinter(printer))
                    throw new InvalidOperationException($"EndDocPrinter failed. Win32={Marshal.GetLastWin32Error()}");
                documentStarted = false;
            }
            catch
            {
                // Do not finish a partial EPL job after a driver/write error.
                if (documentStarted && !AbortPrinter(printer))
                    AsyncFileLogService.Current.Error($"AbortPrinter failed. Win32={Marshal.GetLastWin32Error()}");
                throw;
            }
            finally
            {
                if (unmanaged != IntPtr.Zero) Marshal.FreeCoTaskMem(unmanaged);
                ClosePrinter(printer);
            }
        }
    }
}
