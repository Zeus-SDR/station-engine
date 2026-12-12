// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Zeus.Server;

internal readonly record struct DiversityVoiceWeightScore(string Stage, string Outcome, double Gain, double PhaseDeg,
    int? BetterAntenna, double? BetterAntennaSnrDb, double? CombinedSnrDb, double? DeltaDb, double? TrainingSnrDb,
    string SoloScope, int? LowHz, int? HighHz);

internal sealed class DiversityVoiceTrace : IDisposable
{
    private const string Prefix = "diversity-weights-";
    private readonly DiversityRfSweepReport _report;
    private readonly ILogger _log;
    private StreamWriter? _writer;

    internal DiversityVoiceTrace(DiversityRfSweepReport report, ILogger log, string? traceDirectory)
    {
        _report = report;
        _log = log;
        try
        {
            string directory = traceDirectory ?? PrefsDbPath.LogDir();
            Directory.CreateDirectory(directory);
            string name = $"{Prefix}{Guid.NewGuid():N}.csv";
            var file = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            _writer = new StreamWriter(file, new UTF8Encoding(false), 64 * 1024);
            _writer.WriteLine("kind,adc0Db,adc1Db,rfStage,capture,weightStage,outcome,referenceAntenna,gain,phaseDeg,betterAntenna,betterAntennaSnrDb,combinedSnrDb,deltaDb,trainingSnrDb,soloScope,lowHz,highHz");
            report.TraceFile = name;
            // Keep this run and the three most recent traces created by this feature.
            foreach (var old in new DirectoryInfo(directory).EnumerateFiles(Prefix + "*.csv")
                .Where(f => f.Name != name && Guid.TryParseExact(Path.GetFileNameWithoutExtension(f.Name)[Prefix.Length..], "N", out _))
                .OrderByDescending(f => f.LastWriteTimeUtc).Skip(3))
            {
                try { old.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Failed(ex); }
    }

    internal void Write(DiversityAttenuationPair pair, string stage, int capture, int reference, string kind,
        string outcome, DiversityVoiceWeightScore? score = null)
    {
        if (_writer is not { } writer) return;
        try
        {
            outcome = "\"" + outcome.Replace("\"", "\"\"") + "\"";
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{kind},{pair.Adc0},{pair.Adc1},{stage},{capture},{score?.Stage},{outcome},{reference + 1},{score?.Gain:R},{score?.PhaseDeg:R},{score?.BetterAntenna},{score?.BetterAntennaSnrDb:R},{score?.CombinedSnrDb:R},{score?.DeltaDb:R},{score?.TrainingSnrDb:R},{score?.SoloScope},{score?.LowHz},{score?.HighHz}"));
            if (score.HasValue) _report.WeightScores++;
            else writer.Flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Failed(ex); }
    }

    internal sealed class Capture(DiversityVoiceTrace owner, DiversityAttenuationPair pair, string stage,
        int number, int reference, DiversitySnrCapture buffer, CancellationToken token, CancellationToken listening) : IDisposable
    {
        internal string? Outcome { get; set; }
        internal void Weight(DiversityVoiceWeightScore row) => owner.Write(pair, stage, number, reference, "weight", row.Outcome, row);
        public void Dispose()
        {
            bool complete = buffer.Completion.Task.IsCompletedSuccessfully && buffer.Completion.Task.Result;
            string interrupted = token.IsCancellationRequested ? "request-canceled"
                : listening.IsCancellationRequested ? "listen-window-ended" : "interrupted";
            owner.Write(pair, stage, number, reference, "capture", Outcome ?? interrupted + (complete ? "-after-iq" : "-incomplete-iq"));
        }
    }

    private void Failed(Exception ex)
    {
        _report.TraceIncomplete = true;
        _log.LogWarning(ex, "Diversity weight trace could not be written");
        Dispose();
    }

    public void Dispose()
    {
        var writer = _writer;
        _writer = null;
        try { writer?.Dispose(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _report.TraceIncomplete = true;
            _log.LogWarning(ex, "Diversity weight trace could not be flushed");
        }
    }
}
