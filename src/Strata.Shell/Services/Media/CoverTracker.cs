namespace Strata.Shell.Services.Media;

/// <summary>
/// Decide qué carátula va con lo que suena. Las apps avisan del título y de la imagen por separado, y con el
/// título nuevo muchas todavía entregan la imagen de la canción anterior: darla por buena dejaba la carátula
/// una canción atrás. Por eso se vuelve a leer con cada aviso, y si es la misma que la de antes (puede ser
/// atrasada o del mismo disco) se revisa unas veces más. Las lecturas se numeran: una lenta de la canción
/// anterior no pisa a la nueva.
/// </summary>
internal sealed class CoverTracker
{
    private int _reads, _lastApplied;
    private string _song = "";
    private string? _previousHash;

    /// <summary>Huella de la carátula puesta (null: ninguna).</summary>
    public string? Hash { get; private set; }

    /// <summary>Hay que volver a leerla en un momento: no llegó o sigue siendo la de la canción anterior.</summary>
    public bool Doubtful => Hash is null || Hash == _previousHash;

    /// <summary>Empieza una lectura para esa canción. Devuelve su número y si es otra canción.</summary>
    public (int Read, bool NewSong) Begin(string song)
    {
        bool other = song != _song;
        if (other)
        {
            _song = song;
            _previousHash = Hash;
        }
        return (++_reads, other);
    }

    /// <summary>
    /// Terminó una lectura. False si no hay que cambiar nada: llegó tarde (ya hay una posterior o es otra
    /// canción) o es la misma imagen que está puesta.
    /// </summary>
    public bool Finish(int read, string song, string? hash)
    {
        if (read <= _lastApplied || song != _song)
            return false;
        _lastApplied = read;
        // Una lectura que falla no borra la que ya se confirmó.
        if (hash == Hash || hash is null && !Doubtful)
            return false;
        Hash = hash;
        return true;
    }

    /// <summary>Ya no suena nada.</summary>
    public void Reset()
    {
        _lastApplied = _reads; // lo que quede leyéndose ya no cuenta
        (_song, _previousHash, Hash) = ("", null, null);
    }
}
