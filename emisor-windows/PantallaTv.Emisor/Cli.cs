using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace PantallaTv.Emisor;

/// <summary>
/// Modo de consola para probar y automatizar sin la bandeja.
/// <code>
/// PantallaTv.exe --descubrir [--seg 6]
/// PantallaTv.exe --cli --ip 10.0.0.20 [--puerto 5600] [--fps 60] [--kbps 8000] [--seg 30] [--telemetria] [--sin-audio] [--no-silenciar] [--tuberia nativa|amf-gpu|amf|nvenc|qsv|mf|x264] (sin --tuberia: la nativa y, si falla, las de ffmpeg si está) [--clave 4] [--codec-extra "-enforce_hrd 0"] [--monitor 1|virtual|virtual2|virtual3|virtual4] [--reconectar] [--sin-tapa] (sin --sin-tapa y con la casilla marcada en los ajustes, la tapa cerrada no suspende el equipo mientras transmite)
///     (solo con la nativa:) [--latido 30] [--sin-cursor]; --kbps es el tope y --clave, una clave de seguridad (0 = solo a pedido)
/// PantallaTv.exe --monitores | --audio-info | --quitar-silencio | --restaurar-audio
/// PantallaTv.exe --diagnostico   (informe para mandar si algo no funciona; queda en %LOCALAPPDATA%\PantallaTv\)
/// PantallaTv.exe --monitor-virtual estado|conectar [n]|desconectar [n]   (hasta 4 monitores virtuales; sin n, el 1; estado los lista todos)
/// PantallaTv.exe --manifiesto-url https://servidor/emisor-windows.json
/// </code>
/// <c>--manifiesto-url</c> (para probar las actualizaciones) abre el programa de bandeja normal, pero lee el
/// manifiesto de esa dirección https (y la firma de la misma más <c>.sig</c>) en vez del publicado en GitHub.
/// No abre ningún hueco: la firma con la clave del proyecto se exige igual, y la descarga tiene que seguir siendo de
/// <c>https://github.com/itatagroup/pantalla-tv/releases/download/</c>. Si el programa ya estaba abierto no cambia nada
/// (la segunda instancia solo le pide que muestre su ventana): ciérralo antes o usa <c>PANTALLATV_PERFIL</c>.
/// </summary>
internal static class Cli
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int pid);

    public static bool Pedido(string[] args) => args.Contains("--cli") || args.Contains("--diagnostico") || args.Contains("--descubrir") || args.Contains("--audio-info") || args.Contains("--quitar-silencio") || args.Contains("--restaurar-audio") || args.Contains("--monitores") || args.Contains("--monitor-virtual");

    public static async Task<int> EjecutarAsync(string[] args)
    {
        var conConsola = AttachConsole(-1); // la consola de quien nos lanzó (el programa es de ventanas)
        if (args.Contains("--diagnostico")) return Diagnosticar(conConsola);
        if (args.Contains("--restaurar-audio")) return RestaurarAudio();
        if (args.Contains("--quitar-silencio")) return QuitarSilencio();
        if (args.Contains("--audio-info")) return AudioInfo();
        if (args.Contains("--monitor-virtual"))
        {
            // «--monitor-virtual conectar 2»: el número es lo que sigue a la orden, si no es otra opción («--seg 5»).
            var orden = Texto(args, "--monitor-virtual");
            var numero = orden is null ? null : Texto(args, orden);
            return ComandoMonitorVirtual(orden, numero is not null && numero.StartsWith("--", StringComparison.Ordinal) ? null : numero);
        }
        if (args.Contains("--monitores"))
        {
            foreach (var m in Monitores.Listar())
                Console.WriteLine($"{m.Indice}\t{m.Ancho}x{m.Alto}\t{(m.Principal ? "principal" : "")}\t{m.Nombre}\t{m.Descripcion}\tadaptador {m.Adaptador} ({m.NombreAdaptador}), salida {m.Salida}");
            foreach (var linea in LineasMonitorVirtual()) Console.WriteLine(linea);
            return 0;
        }
        var seg = Numero(args, "--seg", args.Contains("--descubrir") ? 6 : 0);
        return args.Contains("--descubrir") ? await DescubrirAsync(seg) : await TransmitirAsync(args, seg);
    }

    /// <summary>Sin consola (lanzado desde un acceso directo o con doble clic) el informe se abre en el Bloc de notas.</summary>
    private static int Diagnosticar(bool conConsola)
    {
        var ruta = Diagnostico.Generar(conConsola ? Console.WriteLine : null);
        if (conConsola) Console.WriteLine($"{Environment.NewLine}Guardado en {ruta}");
        else Diagnostico.Abrir(ruta);
        return 0;
    }

    /// <summary>El dispositivo de salida por defecto, su formato y si está en silencio. Lanza si no hay.</summary>
    internal static string DescribirAudio()
    {
        using var dispositivos = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        using var d = dispositivos.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
        var f = d.AudioClient.MixFormat;
        return $"{d.FriendlyName}: {f.SampleRate} Hz, {f.Channels} canales, {f.BitsPerSample} bits; silenciado={d.AudioEndpointVolume.Mute}; volumen={d.AudioEndpointVolume.MasterVolumeLevelScalar:P0}";
    }

    /// <summary>Una línea por monitor virtual (número, salida de Windows, conectado o no), o «no instalado».</summary>
    internal static IReadOnlyList<string> LineasMonitorVirtual() =>
        LineasMonitorVirtual(MonitorVirtual.DetectarTodos().Select(v => (v.Numero, v.Dispositivo, v.EstaConectado())).ToList());

    internal static IReadOnlyList<string> LineasMonitorVirtual(IReadOnlyList<(int Numero, string Dispositivo, bool Conectado)> monitores) =>
        monitores.Count == 0
            ? ["monitor virtual: no instalado"]
            : [$"monitor virtual: instalado, {monitores.Count} {(monitores.Count == 1 ? "salida" : "salidas")} (se piden con virtual, virtual2…)",
               .. monitores.Select(m => $"monitor virtual {m.Numero}: {m.Dispositivo}, {(m.Conectado ? "conectado al escritorio" : "desconectado")}")];

    /// <summary>
    /// Diagnóstico del monitor virtual: <c>estado</c> (todos), <c>conectar [n]</c> o <c>desconectar [n]</c> (sin <c>n</c>, el 1).
    /// </summary>
    private static int ComandoMonitorVirtual(string? orden, string? numeroTexto)
    {
        if (orden is not ("estado" or "conectar" or "desconectar"))
        {
            Console.Error.WriteLine("Uso: --monitor-virtual estado|conectar [n]|desconectar [n]   (n: 1 a " + Controlador.MonitoresVirtuales + ", sin n el 1)");
            return 1;
        }
        var numero = 1;
        if (orden != "estado" && numeroTexto is not null
            && (!int.TryParse(numeroTexto, out numero) || numero < 1 || numero > Controlador.MonitoresVirtuales))
        {
            Console.Error.WriteLine($"El monitor virtual «{numeroTexto}» no existe. Pon un número del 1 al {Controlador.MonitoresVirtuales}, por ejemplo: --monitor-virtual {orden} 2");
            return 1;
        }
        var todos = MonitorVirtual.DetectarTodos();
        if (todos.Count == 0)
        {
            Console.WriteLine("monitor virtual: no instalado");
            return orden == "estado" ? 0 : 2;
        }
        if (orden == "estado")
        {
            foreach (var linea in LineasMonitorVirtual()) Console.WriteLine(linea);
            return 0;
        }
        var v = todos.FirstOrDefault(m => m.Numero == numero);
        if (v is null)
        {
            Console.Error.WriteLine(MonitorVirtual.TextoNoExiste(numero));
            return 2;
        }
        if (orden == "conectar")
        {
            var r = v.Conectar(TimeSpan.FromSeconds(20));
            Console.WriteLine($"conectar {numero}: {r}");
            if (v.AvisoTopologia is { } aviso) Console.WriteLine(aviso);
            if (v.AvisoGrafica is { } grafica) Console.WriteLine(grafica);
            if (r == MonitorVirtual.Resultado.Fallo)
            {
                if (v.Motivo is { } motivo) Console.Error.WriteLine(motivo);
                return 3;
            }
            v.OlvidarMarca(); // conectado a mano: que el próximo arranque no lo quite
        }
        else
        {
            var ok = v.Liberar();
            Console.WriteLine($"desconectar {numero}: {(ok ? "listo" : "no se pudo")}");
            if (!ok) return 3;
        }
        foreach (var linea in LineasMonitorVirtual()) Console.WriteLine(linea);
        return 0;
    }
    /// <summary>
    /// Rescate del audio exclusivo (F5): devuelve la salida de las apps que mandamos a la tele y se quedaron así porque el
    /// programa se cerró de golpe, y quita el silencio del PC (lo mismo que <c>--quitar-silencio</c>).
    /// Una app que no está abierta no se puede tocar: queda anotada y se devuelve la próxima vez que se abra el programa.
    /// </summary>
    private static int RestaurarAudio()
    {
        var r = AudioExclusivo.RestaurarPendientes();
        foreach (var exe in r.Restauradas) Console.WriteLine($"devuelta la salida de {exe}");
        foreach (var exe in r.Pendientes) Console.WriteLine($"pendiente (no está abierta, abre la app y vuelve a correr esto): {exe}");
        if (r.Restauradas.Count == 0 && r.Pendientes.Count == 0) Console.WriteLine("no había rutas de audio anotadas");
        return QuitarSilencio();
    }

    /// <summary>Rescate: si el programa se cerró de golpe mientras tenía silenciado el PC.</summary>
    private static int QuitarSilencio()
    {
        using (var dispositivos = new NAudio.CoreAudioApi.MMDeviceEnumerator())
        using (var d = dispositivos.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia))
            d.AudioEndpointVolume.Mute = false;
        return AudioInfo();
    }

    /// <summary>Diagnóstico: el dispositivo de salida por defecto, su formato y si está en silencio.</summary>
    private static int AudioInfo()
    {
        try
        {
            Console.WriteLine(DescribirAudio());
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Sin dispositivo de sonido: " + e.Message);
            return 1;
        }
    }

    private static async Task<int> DescubrirAsync(int seg)
    {
        using var d = new Descubridor();
        d.Iniciar();
        if (d.Problema is { } p)
        {
            Console.Error.WriteLine(p);
            return 1;
        }
        await Task.Delay(TimeSpan.FromSeconds(seg));
        var tvs = d.Vigentes();
        foreach (var tv in tvs)
        {
            var pantalla = d.PantallaDe(tv) is { } pt ? $"{pt} ({pt.Tipo})" : "pantalla sin informar";
            Console.WriteLine($"{tv.Nombre}\t{tv.Direccion}\t{tv.Puerto}\t{pantalla}");
        }
        if (tvs.Count == 0) Console.WriteLine("No se vio ningún receptor.");
        if (Red.Aviso(Red.PublicasConectadas()) is { } aviso) Console.WriteLine(aviso);
        return tvs.Count > 0 ? 0 : 2;
    }

    private static async Task<int> TransmitirAsync(string[] args, int seg)
    {
        var ip = Texto(args, "--ip");
        if (ip is null || Mando.LeerIp(ip) is not { } dir)
        {
            Console.Error.WriteLine("Falta --ip <dirección de la TV>.");
            return 1;
        }

        // Como la bandeja: la tapa cerrada no suspende el equipo mientras dura la transmisión (se devuelve al salir). Sin la vigilancia
        // de la batería: esto es para probar, con --seg o Ctrl+C.
        using var tapa = EnergiaTapa.Crear();
        if (!args.Contains("--sin-tapa") && Ajustes.Cargar().SeguirConTapaCerrada)
        {
            // Si otra copia (la bandeja) ya cambió la tapa, ella manda: esta no aplica ni restaura (lo decide EnergiaTapa por la marca).
            if (!tapa.Empezar(out var avisoTapa)) { if (avisoTapa is not null) Console.WriteLine(avisoTapa); }
            else Console.WriteLine(tapa.Resultado switch
            {
                ResultadoTapa.Cambiada => "tapa cerrada: no suspende mientras se transmite",
                ResultadoTapa.YaEstaba => "tapa cerrada: la configuración ya evitaba la suspensión; no se cambió nada",
                ResultadoTapa.DeOtraCopia => "tapa cerrada: otra copia del programa ya la cambió y ella manda (la consola no vigila si esa termina)",
                _ => "tapa cerrada: NO se pudo cambiar la configuración de energía (mira el registro): cerrar la tapa puede cortar la transmisión",
            });
            // Ctrl+C, cerrar la consola o terminar el proceso: la tapa se devuelve igual que al salir normalmente.
            AppDomain.CurrentDomain.ProcessExit += (_, _) => tapa.Dispose();
            Console.CancelKeyPress += (_, _) => tapa.Dispose();
        }

        var eleccion = Texto(args, "--monitor");
        Monitores.Preparado preparado;
        try
        {
            preparado = MonitorVirtual.NumeroDeNombre(eleccion) is not null
                ? Monitores.Preparar(eleccion, Console.WriteLine, Mando.LeerModo(Texto(args, "--modo-virtual")))
                : new Monitores.Preparado(Monitores.Elegir(Numero(args, "--monitor", 0)), () => { });
        }
        catch (EmisionException e)
        {
            Console.Error.WriteLine(e.Message);
            return 3;
        }
        try
        {
            return await TransmitirAsync(args, seg, dir, preparado.Monitor);
        }
        finally
        {
            preparado.Liberar(); // desconecta el monitor virtual si lo conectamos nosotros
        }
    }

    private static async Task<int> TransmitirAsync(string[] args, int seg, IPAddress dir, Monitor pantalla)
    {
        var op = new OpcionesEmision(Numero(args, "--fps", 60), Numero(args, "--kbps", 8000),
            pantalla.Ancho, pantalla.Alto,
            Monitores.EsElVirtual(pantalla), Texto(args, "--ffmpeg"), Texto(args, "--tuberia"), !args.Contains("--sin-audio"), !args.Contains("--no-silenciar"),
            Numero(args, "--clave", 0), Texto(args, "--codec-extra"), pantalla.Salida, pantalla.Adaptador, pantalla.Nombre,
            Numero(args, "--latido", Nativa.TuberiaNativa.LatidoPorDefecto), !args.Contains("--sin-cursor"));
        using var telemetria = args.Contains("--telemetria") ? new Telemetria(Ajustes.CarpetaTelemetria) : null;
        if (telemetria is not null) Console.WriteLine($"Telemetría en {telemetria.Ruta}");

        void AlEstado(EstadoEmision e) => Console.WriteLine($"[{e.Fase}] {e.Detalle}");
        void AlMedir(Estadisticas e) => Console.WriteLine(
            $"{e.Fps,5:F1} fps  {e.Mbps,5:F2} Mb/s  tirados {e.Tirados}  audio {e.AudioPaqS,2:F0} paq/s  RTT {(e.RttMs is { } r ? $"{r:F0} ms" : "n/d")}"
            + (e.Nativa is { } n ? $"  | nuevos {n.Nuevos} ratón {n.SoloRaton} latidos {n.Latidos} perdidos {n.Perdidos} claves {n.Claves}"
                + $" captura {Ms(n.LatCapturaMs)} codif {Ms(n.LatCodifMs)} (máx {Ms(n.LatCodifMaxMs)}) reinicios {n.Reinicios}" : ""));
        static string Ms(double? v) => v is { } x ? $"{x:F1} ms" : "n/d";
        // --puerto: para receptores en emuladores de Android, cada uno detrás de su «adb forward tcp:N tcp:5600».
        var receptor = new Receptor("TV", dir, Numero(args, "--puerto", Protocolo.PuertoTcp));
        Func<CancellationToken, Task> ejecutar;
        if (args.Contains("--reconectar"))
        {
            var persistente = new EmisionPersistente();
            persistente.CambioDeEstado += AlEstado;
            persistente.NuevasEstadisticas += AlMedir;
            ejecutar = ct => persistente.EjecutarAsync(receptor, op, telemetria, ct);
        }
        else
        {
            var emision = new Emision();
            emision.CambioDeEstado += AlEstado;
            emision.NuevasEstadisticas += AlMedir;
            ejecutar = ct => emision.EjecutarAsync(receptor, op, telemetria, ct);
        }

        using var cts = seg > 0 ? new CancellationTokenSource(TimeSpan.FromSeconds(seg)) : new CancellationTokenSource();
        Console.CancelKeyPress += (_, a) => { a.Cancel = true; cts.Cancel(); };
        try
        {
            await ejecutar(cts.Token);
            return 0;
        }
        catch (EmisionException)
        {
            return 3; // el mensaje ya salió por CambioDeEstado
        }
    }

    /// <summary>La dirección de <c>--manifiesto-url</c>, si es https absoluta; si no, se ignora (y queda en el registro).</summary>
    internal static Uri? UrlManifiesto(string[] args)
    {
        if (Texto(args, "--manifiesto-url") is not { } texto) return null;
        if (Uri.TryCreate(texto, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps) return url;
        Registro.Anotar($"actualizaciones: --manifiesto-url ignorado (no es una dirección https): {texto}");
        return null;
    }

    private static string? Texto(string[] args, string nombre)
    {
        var i = Array.IndexOf(args, nombre);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static int Numero(string[] args, string nombre, int porDefecto) =>
        int.TryParse(Texto(args, nombre), out var n) ? n : porDefecto;
}
