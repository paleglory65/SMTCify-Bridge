
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.Media.Control;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

internal static class Program
{
    private const string Prefix = "http://127.0.0.1:17643/";
    private const string TokenHeader = "X-SMTCify-Token";

    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HangLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StaleLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CoverLimit = TimeSpan.FromSeconds(4);
    private const long SlowReadMs = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly object ReadLock = new();
    private static readonly object CommandLock = new();
    private static readonly object StateLock = new();

    private static string _token = "";
    private static volatile GlobalSystemMediaTransportControlsSessionManager? _manager;
    private static volatile string? _lastSource;
    private static volatile string _phase = "";

    private static int _generation;
    private static Task<MediaStatus>? _inFlight;
    private static DateTime _inFlightStarted = DateTime.MinValue;
    private static Task<CommandResult>? _commandInFlight;
    private static DateTime _commandStarted = DateTime.MinValue;
    private static MediaStatus? _lastGood;
    private static DateTime _lastGoodAt = DateTime.MinValue;
    private static DateTime _lastTimeoutLog = DateTime.MinValue;

    private static void Log(string message) =>
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} [SMTCify Windows] {message}");

    private static bool IsCurrent(int generation) =>
        generation == Volatile.Read(ref _generation);

    private static void SetPhase(int generation, string phase)
    {
        lock (StateLock)
        {
            if (generation == _generation)
                _phase = phase;
        }
    }

    private static int InvalidateReadGeneration()
    {
        lock (StateLock)
        {
            int generation = Interlocked.Increment(ref _generation);
            _manager = null;
            return generation;
        }
    }

    private static async Task Main()
    {
        using var instance = new Mutex(
            false, @"Local\SMTCify.Bridge.17643", out bool isFirstInstance);

        if (!isFirstInstance)
        {
            Console.Error.WriteLine(
                "[SMTCify Windows] Ya hay otra instancia en ejecución. Saliendo.");
            return;
        }

        string dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SMTCify");

        try
        {
            Directory.CreateDirectory(dataDirectory);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"No se pudo crear la carpeta de datos ({dataDirectory}): {ex.Message}");
            Environment.ExitCode = 1;
            return;
        }

        string tokenPath = Path.Combine(dataDirectory, "bridge-token.txt");

        using var listener = new HttpListener();
        listener.Prefixes.Add(Prefix);

        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            Console.Error.WriteLine($"No se pudo iniciar HTTP: {ex.Message}");
            Environment.ExitCode = 1;
            return;
        }

        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        string tempPath = tokenPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            await File.WriteAllTextAsync(
                tempPath, _token, new UTF8Encoding(false));

            File.Move(tempPath, tokenPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"No se pudo guardar el token ({tokenPath}): {ex.Message}");

            try { File.Delete(tempPath); } catch { }

            listener.Stop();
            Environment.ExitCode = 1;
            return;
        }

        Log("API iniciada.");
        Console.WriteLine($"Dirección: {Prefix}");
        Console.WriteLine($"Token guardado en: {tokenPath}");
        Console.WriteLine("Presiona Ctrl+C para detener el servicio.");

        using var cancellation = new CancellationTokenSource();

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
            listener.Stop();
        };

        while (!cancellation.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext context;

            try
            {
                context = await listener.GetContextAsync();
            }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }

            _ = HandleRequestAsync(context);
        }

        GC.KeepAlive(instance);
    }

    private static async Task HandleRequestAsync(HttpListenerContext context)
    {
        HttpListenerResponse response = context.Response;
        bool responseStarted = false;

        try
        {
            HttpListenerRequest request = context.Request;
            string path = request.Url?.AbsolutePath ?? "/";

            response.Headers["Cache-Control"] = "no-store";
            response.Headers["X-Content-Type-Options"] = "nosniff";

            if (path == "/status")
            {
                if (request.HttpMethod != "GET")
                {
                    responseStarted = true;
                    await WriteJsonAsync(response, 405,
                        new { error = "method_not_allowed" });
                    return;
                }

                MediaStatus status = await GetStatusAsync();
                responseStarted = true;
                await WriteJsonAsync(response, 200, status);
                return;
            }

            if (path.StartsWith("/command/", StringComparison.Ordinal))
            {
                if (request.HttpMethod != "POST")
                {
                    responseStarted = true;
                    await WriteJsonAsync(response, 405,
                        new { error = "method_not_allowed" });
                    return;
                }

                if (!TokenMatches(request.Headers[TokenHeader]))
                {
                    responseStarted = true;
                    await WriteJsonAsync(response, 401,
                        new { error = "unauthorized" });
                    return;
                }

                string command = path["/command/".Length..];

                if (command.Length == 0 || command.Contains('/'))
                {
                    responseStarted = true;
                    await WriteJsonAsync(response, 400,
                        new { error = "invalid_command" });
                    return;
                }

                CommandResult result = await ExecuteCommandAsync(command);
                responseStarted = true;

                await WriteJsonAsync(response,
                    result.Success ? 200 : 400, result);
                return;
            }

            if (path == "/cover")
            {
                if (request.HttpMethod != "GET")
                {
                    responseStarted = true;
                    await WriteJsonAsync(response, 405,
                        new { error = "method_not_allowed" });
                    return;
                }

                int size = 128;

                if (int.TryParse(request.QueryString["size"], out int requested))
                    size = Math.Clamp(requested, 32, 256);

                string? title = request.QueryString["title"];
                CoverResult result = await GetCoverAsync(size, title);

                if (result.Stale)
                {
                    responseStarted = true;
                    await WriteJsonAsync(response, 409,
                        new { error = "stale_cover" });
                    return;
                }

                byte[]? cover = result.Png;

                if (cover is null)
                {
                    responseStarted = true;
                    await WriteJsonAsync(response, 404,
                        new { error = "no_cover" });
                    return;
                }

                responseStarted = true;
                response.StatusCode = 200;
                response.ContentType = "image/png";
                response.ContentLength64 = cover.Length;
                await response.OutputStream.WriteAsync(cover);
                response.Close();
                return;
            }

            responseStarted = true;
            await WriteJsonAsync(response, 404,
                new { error = "not_found" });
        }
        catch (Exception ex)
        {
            Log($"Error procesando solicitud: {ex.Message}");

            if (!responseStarted)
            {
                try
                {
                    responseStarted = true;
                    await WriteJsonAsync(response, 500,
                        new { error = "internal_error" });
                }
                catch
                {
                    // El cliente pudo cerrar la conexión.
                }
            }
        }
        finally
        {
            try { response.Close(); } catch { }
        }
    }

    private static bool TokenMatches(string? suppliedToken)
    {
        if (string.IsNullOrEmpty(suppliedToken))
            return false;

        byte[] supplied = Encoding.UTF8.GetBytes(suppliedToken);
        byte[] expected = Encoding.UTF8.GetBytes(_token);

        return supplied.Length == expected.Length &&
            CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    // Timeout de espera, no cancelación de la operación WinRT subyacente.
    private static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan limit)
    {
        Task finished = await Task.WhenAny(task, Task.Delay(limit));

        if (finished != task)
        {
            _ = task.ContinueWith(
                t => { _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            throw new TimeoutException();
        }

        return await task;
    }

    private static async Task<GlobalSystemMediaTransportControlsSessionManager>
        GetManagerAsync(int generation, bool updateSharedState = true)
    {
        GlobalSystemMediaTransportControlsSessionManager? existing;

        lock (StateLock)
        {
            existing = _manager;

            if (updateSharedState && generation != _generation)
                existing = null;
        }

        if (existing is not null)
            return existing;

        var created =
            await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

        if (!updateSharedState)
            return created;

        lock (StateLock)
        {
            if (generation != _generation)
                return created;

            _manager ??= created;
            return _manager;
        }
    }

    private static bool IsPlaying(
        GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.GetPlaybackInfo().PlaybackStatus ==
                PlaybackStatus.Playing;
        }
        catch
        {
            return false;
        }
    }

    private static GlobalSystemMediaTransportControlsSession? SelectSession(
        GlobalSystemMediaTransportControlsSessionManager manager,
        int generation,
        bool updateSharedState = true)
    {
        var sessions = manager.GetSessions();

        if (sessions.Count == 0)
            return null;

        string? last;

        lock (StateLock)
            last = _lastSource;

        var playing = sessions.Where(IsPlaying).ToList();

        GlobalSystemMediaTransportControlsSession chosen;

        if (playing.Count > 0)
        {
            chosen = playing.FirstOrDefault(
                s => s.SourceAppUserModelId == last) ?? playing[0];
        }
        else
        {
            chosen = sessions.FirstOrDefault(
                s => s.SourceAppUserModelId == last)
                ?? manager.GetCurrentSession()
                ?? sessions[0];
        }

        if (updateSharedState)
        {
            lock (StateLock)
            {
                if (generation == _generation)
                    _lastSource = chosen.SourceAppUserModelId;
            }
        }

        return chosen;
    }

    private static MediaStatus Fallback(string reason)
    {
        lock (StateLock)
        {
            if (_lastGood is not null &&
                DateTime.UtcNow - _lastGoodAt < StaleLimit)
                return _lastGood;
        }

        return new MediaStatus(false,
            Message: $"No se pudo leer la sesión multimedia ({reason}).");
    }

    private static (Task<MediaStatus> Task, int Generation) GetOrStartRead()
    {
        lock (ReadLock)
        {
            if (_inFlight is { IsCompleted: false })
            {
                if (DateTime.UtcNow - _inFlightStarted < HangLimit)
                    return (_inFlight, Volatile.Read(ref _generation));

                Log($"Lectura de SMTC colgada más de {HangLimit.TotalSeconds:0} s " +
                    $"en la fase \"{_phase}\". Se reinicia el administrador.");

                InvalidateReadGeneration();
            }

            int generation = Volatile.Read(ref _generation);
            _inFlightStarted = DateTime.UtcNow;

            _inFlight = Task.Run(() => ReadStatusAsync(generation));
            return (_inFlight, generation);
        }
    }

    private static async Task<MediaStatus> GetStatusAsync()
    {
        var (read, readGeneration) = GetOrStartRead();

        try
        {
            MediaStatus status = await WithTimeout(read, ReadLimit);

            lock (ReadLock)
            {
                lock (StateLock)
                {
                    if (ReferenceEquals(read, _inFlight) &&
                        readGeneration == _generation)
                    {
                        if (status.Available)
                        {
                            _lastGood = status;
                            _lastGoodAt = DateTime.UtcNow;
                        }
                        else
                        {
                            // Lectura correcta sin sesión: se descarta el último
                            // estado para que un timeout posterior no lo devuelva.
                            _lastGood = null;
                            _lastGoodAt = DateTime.MinValue;
                        }
                    }
                }
            }

            return status;
        }
        catch (TimeoutException)
        {
            if (DateTime.UtcNow - _lastTimeoutLog > TimeSpan.FromSeconds(5))
            {
                _lastTimeoutLog = DateTime.UtcNow;
                Log($"La lectura de SMTC superó {ReadLimit.TotalSeconds:0.#} s " +
                    $"(fase: \"{_phase}\").");
            }

            return Fallback("tiempo agotado");
        }
        catch (Exception ex)
        {
            Log($"Error leyendo SMTC (fase \"{_phase}\"): {ex.Message}");

            lock (ReadLock)
            {
                if (ReferenceEquals(read, _inFlight))
                {
                    lock (StateLock)
                    {
                        if (readGeneration == _generation)
                            _manager = null;
                    }
                }
            }

            return Fallback("error");
        }
    }

    private static async Task<MediaStatus> ReadStatusAsync(int generation)
    {
        var timer = Stopwatch.StartNew();

        SetPhase(generation, "administrador");
        var manager = await GetManagerAsync(generation);
        long afterManager = timer.ElapsedMilliseconds;

        SetPhase(generation, "sesión");
        var session = SelectSession(manager, generation);
        long afterSession = timer.ElapsedMilliseconds;

        if (session is null)
        {
            SetPhase(generation, "listo");
            return new MediaStatus(false,
                Message: "No hay una sesión multimedia activa.");
        }

        SetPhase(generation, "propiedades");
        var media = await session.TryGetMediaPropertiesAsync();
        long afterMedia = timer.ElapsedMilliseconds;

        SetPhase(generation, "estado");
        var playback = session.GetPlaybackInfo();
        var timeline = session.GetTimelineProperties();
        string source = session.SourceAppUserModelId;

        var status = new MediaStatus(
            true,
            source,
            PlayerName(source),
            media.Title,
            media.Artist,
            media.AlbumTitle,
            playback.PlaybackStatus.ToString(),
            timeline.Position.TotalSeconds,
            timeline.EndTime.TotalSeconds,
            new ControlState(
                playback.Controls.IsPlayEnabled,
                playback.Controls.IsPauseEnabled,
                playback.Controls.IsNextEnabled,
                playback.Controls.IsPreviousEnabled));

        long total = timer.ElapsedMilliseconds;
        SetPhase(generation, "listo");

        if (total >= SlowReadMs)
        {
            Log($"Lectura lenta: {total} ms " +
                $"(administrador {afterManager} ms, " +
                $"sesión {afterSession - afterManager} ms, " +
                $"propiedades {afterMedia - afterSession} ms).");
        }

        return Normalize(status);
    }

    private static string? PlayerName(string? source)
    {
        if (string.IsNullOrEmpty(source))
            return source;

        if (source.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase))
            return "Apple Music";

        if (source.Contains("MusicBee", StringComparison.OrdinalIgnoreCase))
            return "MusicBee";

        if (source.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
            return "Spotify";

        return source;
    }

    private static MediaStatus Normalize(MediaStatus status)
    {
        bool isApple = status.Source is not null &&
            status.Source.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase);

        if (isApple &&
            string.IsNullOrWhiteSpace(status.Album) &&
            !string.IsNullOrEmpty(status.Artist))
        {
            const string separator = " \u2014 ";
            int index = status.Artist.IndexOf(separator, StringComparison.Ordinal);

            if (index > 0)
            {
                return status with
                {
                    Artist = status.Artist[..index].Trim(),
                    Album = status.Artist[(index + separator.Length)..].Trim()
                };
            }
        }

        return status;
    }

    private static async Task<CommandResult> ExecuteCommandAsync(string command)
    {
        Task<CommandResult> operation;

        lock (CommandLock)
        {
            if (_commandInFlight is { IsCompleted: false })
            {
                if (DateTime.UtcNow - _commandStarted < HangLimit)
                    return new(false, "Hay otro comando en curso, intenta de nuevo.");

                Log($"Comando colgado más de {HangLimit.TotalSeconds:0} s. " +
                    "Se permite iniciar otro intento.");
            }

            int generation = Volatile.Read(ref _generation);
            _commandStarted = DateTime.UtcNow;
            operation = _commandInFlight =
                Task.Run(() => RunCommandAsync(command, generation));
        }

        try
        {
            return await WithTimeout(operation, ReadLimit);
        }
        catch (TimeoutException)
        {
            return new(false, "Windows no respondió a tiempo.");
        }
        catch (Exception ex)
        {
            Log($"Error ejecutando comando: {ex.Message}");
            return new(false, "Error ejecutando el comando.");
        }
    }

    private static async Task<CommandResult> RunCommandAsync(
        string command, int generation)
    {
        var manager = await GetManagerAsync(
            generation, updateSharedState: false);

        var session = SelectSession(
            manager, generation, updateSharedState: false);

        if (session is null)
            return new(false, "No hay una sesión multimedia activa.");

        bool? success = command.ToLowerInvariant() switch
        {
            "play" => await session.TryPlayAsync(),
            "pause" => await session.TryPauseAsync(),
            "toggle" => await session.TryTogglePlayPauseAsync(),
            "next" => await session.TrySkipNextAsync(),
            "previous" => await session.TrySkipPreviousAsync(),
            _ => null
        };

        if (success is null)
            return new(false, "Comando desconocido.");

        return new(success.Value, success.Value
            ? "Comando enviado."
            : "La sesión no aceptó el comando.");
    }

    // Carátula de la sesión actual como PNG cuadrado de size x size.
    // Se lee aparte de /status para no alargar las lecturas de estado.
    private sealed record CoverResult(byte[]? Png, bool Stale = false);

    private static async Task<CoverResult> GetCoverAsync(int size, string? title)
    {
        try
        {
            var manager = _manager;

            if (manager is null)
                return new CoverResult(null);

            return await WithTimeout(
                Task.Run(() => ReadCoverAsync(manager, size, title)),
                CoverLimit);
        }
        catch (Exception ex)
        {
            Log($"No se pudo leer la carátula: {ex.Message}");
            return new CoverResult(null);
        }
    }

    private static async Task<CoverResult> ReadCoverAsync(
        GlobalSystemMediaTransportControlsSessionManager manager,
        int size, string? expectedTitle)
    {
        var session = SelectSession(manager, 0, updateSharedState: false);

        if (session is null)
            return new CoverResult(null);

        var media = await session.TryGetMediaPropertiesAsync();

        // Windows a veces cambia el titulo antes que la miniatura: si no
        // coincide con la cancion que pide el mod, la caratula es la vieja.
        if (!string.IsNullOrWhiteSpace(expectedTitle) &&
            !string.Equals(media.Title?.Trim(), expectedTitle.Trim(),
                StringComparison.OrdinalIgnoreCase))
            return new CoverResult(null, true);

        var thumbnail = media.Thumbnail;

        if (thumbnail is null)
            return new CoverResult(null);

        using var source = await thumbnail.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(source);

        uint width = decoder.PixelWidth;
        uint height = decoder.PixelHeight;

        if (width == 0 || height == 0)
            return new CoverResult(null);

        // Se escala para que el lado menor mida size y se recorta al centro.
        uint side = (uint)size;
        double scale = (double)side / Math.Min(width, height);
        uint scaledWidth = Math.Max(side, (uint)Math.Round(width * scale));
        uint scaledHeight = Math.Max(side, (uint)Math.Round(height * scale));

        var transform = new BitmapTransform
        {
            ScaledWidth = scaledWidth,
            ScaledHeight = scaledHeight,
            InterpolationMode = BitmapInterpolationMode.Fant,
            Bounds = new BitmapBounds
            {
                X = (scaledWidth - side) / 2,
                Y = (scaledHeight - side) / 2,
                Width = side,
                Height = side
            }
        };

        var pixels = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);

        byte[] raw = pixels.DetachPixelData();

        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(
            BitmapEncoder.PngEncoderId, output);

        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            side, side, 96, 96, raw);

        await encoder.FlushAsync();

        byte[] png = new byte[output.Size];

        using var reader = new DataReader(output.GetInputStreamAt(0));
        await reader.LoadAsync((uint)output.Size);
        reader.ReadBytes(png);

        return new CoverResult(png);
    }

    private static async Task WriteJsonAsync(
        HttpListenerResponse response, int statusCode, object data)
    {
        response.StatusCode = statusCode;
        response.ContentType = "application/json; charset=utf-8";

        byte[] bytes = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(data, JsonOptions));

        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private sealed record CommandResult(bool Success, string Message);

    private sealed record ControlState(
        [property: JsonPropertyName("canPlay")] bool CanPlay,
        [property: JsonPropertyName("canPause")] bool CanPause,
        [property: JsonPropertyName("canNext")] bool CanNext,
        [property: JsonPropertyName("canPrevious")] bool CanPrevious);

    private sealed record MediaStatus(
        [property: JsonPropertyName("available")] bool Available,
        [property: JsonPropertyName("source")] string? Source = null,
        [property: JsonPropertyName("player")] string? Player = null,
        [property: JsonPropertyName("title")] string? Title = null,
        [property: JsonPropertyName("artist")] string? Artist = null,
        [property: JsonPropertyName("album")] string? Album = null,
        [property: JsonPropertyName("status")] string? Status = null,
        [property: JsonPropertyName("positionSeconds")] double? PositionSeconds = null,
        [property: JsonPropertyName("durationSeconds")] double? DurationSeconds = null,
        [property: JsonPropertyName("controls")] ControlState? Controls = null,
        [property: JsonPropertyName("message")] string? Message = null);
}
