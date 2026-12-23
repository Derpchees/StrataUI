using System.IO;
using System.Windows;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Strata.Shell.Services.Notifications;

/// <summary>
/// El sonido "Notificación" del esquema de sonidos de Windows, preparado para que se oiga:
/// - En laptops la tarjeta de sonido se duerme para ahorrar energía y tarda en despertar: lo primero
///   que le llega se pierde, y en un sonido de un segundo era casi todo. Delante va un tono grave
///   inaudible que la despierta (con silencio digital no alcanzaba: hay controladores que no lo
///   cuentan como actividad).
/// - El de Windows es suave: se lleva su pico al máximo sin saturar.
/// El resultado se guarda una vez como .wav en la carpeta de datos y se reproduce con WASAPI (en la
/// PC real PlaySound devolvía éxito y no se oía nada, y luego MediaPlayer tampoco sonaba).
/// </summary>
public static class NotificationSound
{
    private static readonly TimeSpan WakeUp = TimeSpan.FromMilliseconds(1200);
    private const float WakeNoise = 0.001f;   // -60 dB a 30 Hz: no se oye (el ruido blanco sí se oía como estática)
    private const float TargetPeak = 0.95f;

    // Abrir la salida de audio tarda decenas de milisegundos: se hace siempre fuera del hilo de la interfaz.
    private static readonly object Gate = new();
    private static WasapiOut? _output;
    private static WaveFileReader? _reader;

    private static string Folder => Path.Combine(Path.GetDirectoryName(Settings.FilePath)!, "Sounds");

    /// <summary>El sonido elegido (importado o el de Strata UI); con <paramref name="source"/>, ese (vista previa).</summary>
    public static void Play(string? source = null)
    {
        source ??= SoundLibrary.Current;
        Task.Run(() =>
        {
            try
            {
                var prepared = source is null ? PrepareChime() : Prepare(source);
                lock (Gate)
                    PlayFile(prepared);
            }
            catch (Exception ex)
            {
                Log.Error("No se pudo preparar el sonido de notificación", ex);
            }
        });
    }

    /// <summary>
    /// Directo al dispositivo de salida con WASAPI (modo compartido, como cualquier app): MediaPlayer
    /// de WPF dejó de sonar dentro de Strata UI sin avisar de ningún error, y así cada falla queda en
    /// el registro.
    /// </summary>
    private static void PlayFile(string file)
    {
        try
        {
            Stop();
            _reader = new WaveFileReader(file);
            _output = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, useEventSync: true, latency: 100);
            var output = _output;
            output.PlaybackStopped += (_, e) =>
            {
                if (e.Exception != null)
                    Log.Error("El sonido de notificación se cortó", e.Exception);
                // En otro hilo: este aviso llega desde el que reproduce, y Stop espera a que ese termine.
                Task.Run(() =>
                {
                    lock (Gate)
                        if (ReferenceEquals(output, _output))
                            Stop();
                });
            };
            _output.Init(_reader);
            _output.Play();
            Log.Info("Sonido de notificación: " + Path.GetFileName(file));
        }
        catch (Exception ex)
        {
            Log.Error("No se pudo reproducir el sonido de notificación", ex);
            Stop();
        }
    }

    private static void Stop()
    {
        var output = _output;
        _output = null;
        try
        {
            output?.Stop();
            output?.Dispose();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
        }
        _reader?.Dispose();
        _reader = null;
    }

    // ── Sonido propio ───────────────────────────────────────────────────────

    private const int Rate = 48000;

    /// <summary>
    /// El sonido de Strata UI: un "tin" de vaso de vidrio, simple y rápido. Un golpe casi instantáneo
    /// sin ruido de impacto, el tono del cristal (~1,3 kHz) con una gemela apenas desafinada
    /// (el leve vibrar del vidrio) y los parciales no armónicos de un vaso, que se apagan primero.
    /// Menos de medio segundo. Se arma en código (no hay archivo que distribuir) y se guarda una vez como .wav.
    /// </summary>
    internal static string PrepareChime()
    {
        const string name = "strata-glass-5.wav";
        string target = Path.Combine(Folder, name);
        if (File.Exists(target))
            return target;
        Directory.CreateDirectory(Folder);
        foreach (var old in Directory.EnumerateFiles(Folder, "*.wav"))
            File.Delete(old);

        WriteWithWake(target, Chime());
        Log.Info("Sonido de notificación preparado: " + name);
        return target;
    }

    /// <summary>Guarda un sonido mono de 48 kHz en estéreo, con el despertador inaudible delante.</summary>
    private static void WriteWithWake(string target, float[] sound)
    {
        var noise = new SignalGenerator(Rate, 1) { Type = SignalGeneratorType.Sin, Frequency = 30, Gain = WakeNoise }.Take(WakeUp);
        var wake = new float[(int)(Rate * WakeUp.TotalSeconds)];
        int got = noise.Read(wake, 0, wake.Length);

        string temp = target + ".tmp";
        using (var writer = new WaveFileWriter(temp, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2)))
        {
            foreach (var mono in new[] { wake.AsSpan(0, got).ToArray(), sound })
            {
                var stereo = new float[mono.Length * 2];
                for (int i = 0; i < mono.Length; i++)
                    stereo[2 * i] = stereo[2 * i + 1] = mono[i];
                writer.WriteSamples(stereo, 0, stereo.Length);
            }
        }
        File.Move(temp, target, overwrite: true);
    }

    // ── Conectar y desconectar por USB ──────────────────────────────────────

    /// <summary>
    /// El sonido de Strata UI al conectar (dos toques de vidrio que suben) o desconectar (que bajan)
    /// algo por USB. Siempre el propio: el importado es para los avisos.
    /// </summary>
    public static void PlayDevice(bool connected)
    {
        Task.Run(() =>
        {
            try
            {
                var prepared = PrepareDevice(connected);
                lock (Gate)
                    PlayFile(prepared);
            }
            catch (Exception ex)
            {
                Log.Error("No se pudo preparar el sonido de dispositivo", ex);
            }
        });
    }

    /// <summary>El .wav del sonido de conectar o desconectar (aparte: los de los avisos borran los .wav viejos de su carpeta).</summary>
    internal static string PrepareDevice(bool connected)
    {
        string folder = Path.Combine(Folder, "Device");
        string target = Path.Combine(folder, connected ? "connect-1.wav" : "disconnect-1.wav");
        if (File.Exists(target))
            return target;
        Directory.CreateDirectory(folder);
        WriteWithWake(target, DeviceTones(connected));
        Log.Info("Sonido de dispositivo preparado: " + Path.GetFileName(target));
        return target;
    }

    /// <summary>Dos toques del vaso a una cuarta de distancia (Si5 y Mi6), el segundo 90 ms después.</summary>
    internal static float[] DeviceTones(bool connected)
    {
        double low = 988, high = 1319;
        var first = Glass(connected ? low : high, 0.3);
        var second = Glass(connected ? high : low, 0.45);
        int offset = (int)(Rate * 0.09);
        var samples = new float[offset + second.Length];
        for (int i = 0; i < first.Length; i++)
            samples[i] += first[i] * 0.8f;
        for (int i = 0; i < second.Length; i++)
            samples[offset + i] += second[i];
        float peak = samples.Max(Math.Abs);
        for (int i = 0; i < samples.Length; i++)
            samples[i] *= GlassPeak / peak;
        return samples;
    }

    /// <summary>Las muestras del vaso (mono, 48 kHz, pico en <see cref="GlassPeak"/>).</summary>
    internal static float[] Chime() => Glass(1319, 0.45);   // Mi6: un vaso de cristal grande, no una copa fina

    /// <summary>Un toque de vaso con ese tono y esa duración (mono, 48 kHz, pico en <see cref="GlassPeak"/>).</summary>
    private static float[] Glass(double fundamental, double seconds)
    {
        var samples = new float[(int)(Rate * seconds)];
        // Parciales del cristal: (proporción con el tono, nivel, caída en segundos). Los agudos se apagan antes.
        (double Ratio, double Level, double Decay)[] partials =
        [
            (1.0, 1.0, 0.2),
            (1.0021, 0.55, 0.2),    // gemela desafinada: el vibrar del vidrio
            (2.73, 0.1, 0.04),      // los agudos, suaves: fuertes sonaban saturados
            (5.38, 0.03, 0.015),
        ];
        // Sin clic de ruido en el golpe: sonaba como estática al principio.
        for (int i = 0; i < samples.Length; i++)
        {
            double t = (double)i / Rate;
            double attack = t < 0.003 ? t / 0.003 : 1; // golpe: 3 ms
            double tone = 0;
            foreach (var (ratio, level, decay) in partials)
                tone += level * Math.Sin(2 * Math.PI * fundamental * ratio * t) * Math.Exp(-t / decay);
            samples[i] = (float)(attack * tone);
        }
        // Final sin chasquido: los últimos 60 ms bajan a cero.
        int fade = (int)(Rate * 0.06);
        for (int i = 0; i < fade; i++)
            samples[samples.Length - 1 - i] *= (float)i / fade;
        float peak = samples.Max(Math.Abs);
        for (int i = 0; i < samples.Length; i++)
            samples[i] *= GlassPeak / peak;
        return samples;
    }

    /// <summary>Un poco más bajo que el resto: un agudo de cristal al máximo molesta.</summary>
    private const float GlassPeak = 0.4f;

    /// <summary>El .wav preparado para ese sonido (se arma la primera vez o si cambió el original).</summary>
    internal static string Prepare(string source)
    {
        var info = new FileInfo(source);
        string name = $"{Path.GetFileNameWithoutExtension(source)}-{info.Length}-{info.LastWriteTimeUtc.Ticks}-2.wav"; // -2: despertador sin ruido blanco
        string target = Path.Combine(Folder, name);
        if (File.Exists(target))
            return target;

        Directory.CreateDirectory(Folder);
        foreach (var old in Directory.EnumerateFiles(Folder, "*.wav"))
            File.Delete(old);

        // .wav directo; .mp3, .m4a y .wma con Media Foundation (el de Windows).
        using WaveStream reader = Path.GetExtension(source).Equals(".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(source)
            : new MediaFoundationReader(source);
        var input = reader.ToSampleProvider();
        var format = input.WaveFormat;
        var samples = new List<float>();
        var buffer = new float[format.SampleRate * format.Channels];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            samples.AddRange(buffer.AsSpan(0, read).ToArray());
        float peak = samples.Count > 0 ? samples.Max(Math.Abs) : 0;
        float gain = peak > 0.001f ? Math.Min(TargetPeak / peak, 8f) : 1f;

        var noise = new SignalGenerator(format.SampleRate, format.Channels) { Type = SignalGeneratorType.Sin, Frequency = 30, Gain = WakeNoise }
            .Take(WakeUp);
        var wake = new float[(int)(format.SampleRate * WakeUp.TotalSeconds) * format.Channels];
        int got = noise.Read(wake, 0, wake.Length);

        string temp = target + ".tmp";
        using (var writer = new WaveFileWriter(temp, WaveFormat.CreateIeeeFloatWaveFormat(format.SampleRate, format.Channels)))
        {
            writer.WriteSamples(wake, 0, got);
            var loud = samples.Select(s => Math.Clamp(s * gain, -1f, 1f)).ToArray();
            writer.WriteSamples(loud, 0, loud.Length);
        }
        File.Move(temp, target, overwrite: true);
        Log.Info($"Sonido de notificación preparado: {name} (×{gain:0.0})");
        return target;
    }
}
