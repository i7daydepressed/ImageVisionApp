using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ImageVisionApp.Services;

internal static class BanknoteDinoProcess {
    internal sealed record Result(int ExitCode, string Output, string Error, IOException? InputError) {
        // передаем в окно причину сбоя без длинного вывода pip или трассировки
        public void EnsureSuccess(string action) {
            if (ExitCode != 0) {
                string details = Error.Trim();
                const int maxLength = 1200;
                if (details.Length > maxLength) {
                    details = details[^maxLength..];
                }
                throw new InvalidOperationException($"{action} (код {ExitCode}). {details}".TrimEnd());
            }
            if (InputError is not null) {
                throw new IOException("Не удалось передать снимок в Grounding DINO.", InputError);
            }
        }
    }

    // работаем без оболочки и читаем вывод параллельно с записью, чтобы не заполнить каналы процесса
    public static async Task<Result> RunAsync(string executable, string workingDirectory, string[] arguments,
        CancellationToken token, byte[]? input = null, IProgress<string>? progress = null) {
        token.ThrowIfCancellationRequested();
        ProcessStartInfo start = new(executable) {
            WorkingDirectory = workingDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments) {
            start.ArgumentList.Add(argument);
        }

        using Process process = Start(start);
        Task<string> output = progress is null
            ? process.StandardOutput.ReadToEndAsync()
            : ReportOutputAsync(process.StandardOutput, progress);
        Task<string> errors = process.StandardError.ReadToEndAsync();
        Task<IOException?> send = SendInputAsync(process.StandardInput.BaseStream, input);
        Task completion = Task.WhenAll(send, output, errors, process.WaitForExitAsync());
        try {
            await completion.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) {
            Stop(process);
            try {
                await completion.ConfigureAwait(false);
            }
            catch (IOException) {
                // при остановке процесса каналы могут закрыться во время чтения
            }
            throw;
        }

        token.ThrowIfCancellationRequested();
        return new Result(process.ExitCode, await output.ConfigureAwait(false), await errors.ConfigureAwait(false),
            await send.ConfigureAwait(false));
    }

    // нормализуем ошибку запуска Python для установщика и детектора
    private static Process Start(ProcessStartInfo start) {
        try {
            return Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить Python для Grounding DINO.");
        }
        catch (Win32Exception error) {
            throw new InvalidOperationException($"Не удалось запустить Python для Grounding DINO. {error.Message}", error);
        }
    }

    // в режиме установки stdout содержит строки прогресса, в остальных режимах он возвращается целиком
    private static async Task<string> ReportOutputAsync(StreamReader output, IProgress<string> progress) {
        while (await output.ReadLineAsync().ConfigureAwait(false) is { } line) {
            if (!string.IsNullOrWhiteSpace(line)) {
                progress.Report(line);
            }
        }
        return string.Empty;
    }

    // закрываем stdin даже без снимка, а ранний выход процесса проверяем по exit code и stderr
    private static async Task<IOException?> SendInputAsync(Stream input, byte[]? data) {
        try {
            using (input) {
                if (data is not null) {
                    await input.WriteAsync(data).ConfigureAwait(false);
                }
            }
            return null;
        }
        catch (IOException error) {
            return error;
        }
    }

    // завершаем дерево процессов, включая pip при остановке установки
    private static void Stop(Process process) {
        try {
            if (!process.HasExited) {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException) when (process.HasExited) {
            // процесс закончил работу до команды остановки
        }
        catch (Win32Exception) when (process.HasExited) {
            // ос завершила процесс между проверкой и остановкой
        }
    }
}
