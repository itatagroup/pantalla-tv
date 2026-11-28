using System.Globalization;
using System.Runtime.InteropServices;

namespace PantallaTv.Emisor;

/// <summary>El estado de la batería: si el PC va con ella (no enchufado) y cuánta carga queda (null si Windows no lo dice).</summary>
internal readonly record struct Bateria(bool ConBateria, int? Porcentaje);

/// <summary>Los dos ajustes del plan de energía que cambia <see cref="EnergiaTapa"/>.</summary>
internal enum AjusteEnergia
{
    /// <summary>Qué hace el equipo al cerrar la tapa (0 = no hacer nada, 1 = suspender, 2 = hibernar, 3 = apagar).</summary>
    AccionTapa,
    /// <summary>Segundos de inactividad antes de suspender (0 = nunca).</summary>
    EsperaInactivo,
}

/// <summary>Cómo quedó el cambio de la primera transmisión (para decírselo a quien lo pregunta, como la consola).</summary>
internal enum ResultadoTapa
{
    /// <summary>Todavía no se intentó.</summary>
    Ninguno,
    /// <summary>Se cambió la configuración y quedó anotada para devolverla.</summary>
    Cambiada,
    /// <summary>La configuración ya estaba como se necesita: no hubo nada que cambiar.</summary>
    YaEstaba,
    /// <summary>Otra copia viva del programa hizo el cambio: ella manda.</summary>
    DeOtraCopia,
    /// <summary>No se pudo leer o escribir: cerrar la tapa puede cortar la transmisión.</summary>
    NoSePudo,
}

/// <summary>
/// Lo que <see cref="EnergiaTapa"/> necesita de Windows. Una interfaz chica para probar la lógica con un falso: la real es
/// <see cref="EnergiaDeWindows"/>.
/// </summary>
internal interface IEnergiaSistema
{
    /// <summary>El plan de energía activo; null si Windows no lo dice.</summary>
    Guid? PlanActivo();

    /// <summary>¿Existe ese plan todavía? (Se puede haber borrado desde que se anotó en la marca.) Ante la duda, true.</summary>
    bool ExistePlan(Guid plan);

    /// <summary>El valor de ese ajuste en el plan, enchufado o con batería; null si no se pudo leer.</summary>
    uint? Leer(Guid plan, AjusteEnergia ajuste, bool enchufado);

    /// <summary>Guarda el valor del ajuste en ese plan (sin activarlo todavía: ver <see cref="Reaplicar"/>). False si Windows lo rechazó.</summary>
    bool Escribir(Guid plan, AjusteEnergia ajuste, bool enchufado, uint valor);

    /// <summary>Vuelve a activar el plan para que los cambios tomen efecto ya.</summary>
    void Reaplicar(Guid plan);

    /// <summary>Pide (o suelta) que Windows no suspenda el equipo por inactividad. La pantalla puede apagarse igual.</summary>
    void MantenerDespierto(bool activo);

    Bateria LeerBateria();
}

/// <summary>
/// Que la transmisión siga con la tapa del notebook cerrada. Mientras haya al menos una transmisión en curso pone la acción
/// de la tapa en «No hacer nada» y el plazo de suspensión por inactividad en «nunca» (enchufado y con batería) y pide que el
/// equipo no se suspenda; al terminar la última deja todo como estaba. Detalles y fuentes en <c>docs/tapa-cerrada.md</c>.
/// <para>
/// Cambia una configuración del sistema, así que cuida varias cosas: guarda en disco una marca con lo que había (para devolverlo
/// en el siguiente arranque si el programa muere mientras transmite, como la marca del monitor virtual); solo devuelve un valor
/// si sigue como lo dejamos (si la persona lo cambió a mano mientras tanto, no se pisa); si no logra devolverlo, conserva la
/// marca para reintentar; si otra copia viva del programa es dueña de la marca, esa manda y esta no toca el plan; y con batería
/// baja suelta todo para que el equipo vuelva a suspenderse al cerrar la tapa (<see cref="Revisar"/>).
/// </para>
/// </summary>
internal sealed class EnergiaTapa : IDisposable
{
    /// <summary>El valor que se pone en los dos ajustes: «No hacer nada» en la tapa y «nunca» en la suspensión.</summary>
    internal const uint NoHacerNada = 0;

    /// <summary>Con batería, a este porcentaje o menos se detienen las transmisiones y se devuelve la tapa.</summary>
    internal const int UmbralBateria = 15;

    private static readonly (AjusteEnergia Ajuste, bool Enchufado)[] Lados =
    [
        (AjusteEnergia.AccionTapa, true), (AjusteEnergia.AccionTapa, false),
        (AjusteEnergia.EsperaInactivo, true), (AjusteEnergia.EsperaInactivo, false),
    ];

    private readonly IEnergiaSistema _sistema;
    private readonly string _rutaMarca;
    private readonly int _pid;
    private readonly long _inicio;
    private readonly Func<int, long?, bool> _procesoVivo;
    private readonly object _cerrojo = new();

    /// <summary>Tras este número de devoluciones fallidas se descarta la marca: una marca que no se puede cumplir no bloquea para siempre.</summary>
    internal const int MaxIntentos = 3;

    private int _activas;
    private bool _aplicada;
    private bool _frenada;
    private bool _avisadaBateria;
    private bool _cedida; // otra copia viva es dueña del cambio; esta espera a que termine por si tiene que tomarlo
    private Marca? _marca;

    /// <summary>Cómo quedó el último intento de cambiar la configuración.</summary>
    public ResultadoTapa Resultado { get { lock (_cerrojo) return _resultado; } }
    private ResultadoTapa _resultado;

    /// <param name="rutaMarca">Dónde se guarda la marca (<see cref="RutaMarcaPorDefecto"/>).</param>
    /// <param name="pid">El PID de este proceso: dueño de la marca.</param>
    /// <param name="inicio">La hora de inicio de este proceso (ticks UTC; va en la marca para distinguirlo de otro que reutilice el PID).</param>
    /// <param name="procesoVivo">Si ese PID, con esa hora de inicio, es otra copia del programa que sigue corriendo (su marca no se toca).</param>
    public EnergiaTapa(IEnergiaSistema sistema, string rutaMarca, int pid, long inicio, Func<int, long?, bool> procesoVivo)
    {
        _sistema = sistema;
        _rutaMarca = rutaMarca;
        _pid = pid;
        _inicio = inicio;
        _procesoVivo = procesoVivo;
    }

    /// <summary>Para las pruebas: sin hora de inicio, el dueño se decide solo por el PID.</summary>
    internal EnergiaTapa(IEnergiaSistema sistema, string rutaMarca, int pid, Func<int, bool> procesoVivo)
        : this(sistema, rutaMarca, pid, 0, (p, _) => procesoVivo(p))
    {
    }

    /// <summary>La de verdad: Windows, la marca en %AppData% y este proceso.</summary>
    public static EnergiaTapa Crear() =>
        new(new EnergiaDeWindows(), RutaMarcaPorDefecto, Environment.ProcessId, InicioDeEsteProceso(), DuenoVivo);

    private static long InicioDeEsteProceso()
    {
        try
        {
            using var yo = System.Diagnostics.Process.GetCurrentProcess();
            return yo.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return 0; }
    }

    internal static string RutaMarcaPorDefecto => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PantallaTv", "tapa-cerrada.marca");

    /// <summary>¿Está puesta la tapa en «No hacer nada» por nosotros ahora?</summary>
    public bool Aplicada { get { lock (_cerrojo) return _aplicada; } }

    /// <summary>Cuántas transmisiones la están usando.</summary>
    public int Activas { get { lock (_cerrojo) return _activas; } }

    /// <summary>¿Es batería baja? (con batería y a <see cref="UmbralBateria"/> % o menos).</summary>
    internal static bool EsBateriaBaja(Bateria b, out int carga)
    {
        carga = b.Porcentaje ?? 100;
        return b.ConBateria && b.Porcentaje is { } p && p <= UmbralBateria;
    }

    /// <summary>
    /// Empieza una transmisión. La primera cambia la tapa; las demás solo suman. Devuelve false si esta transmisión no cuenta (batería
    /// baja: transmite normal y la tapa suspende como siempre); entonces <paramref name="aviso"/> trae el texto del globo la primera
    /// vez que pasa mientras siga la batería baja. Si el cambio no se puede hacer (Windows no deja leer o escribir) la transmisión
    /// sigue igual y cuenta: solo que cerrar la tapa la cortará.
    /// </summary>
    public bool Empezar(out string? aviso)
    {
        lock (_cerrojo)
        {
            aviso = null;
            if (EsBateriaBaja(_sistema.LeerBateria(), out var carga))
            {
                if (!_avisadaBateria)
                {
                    _avisadaBateria = true;
                    aviso = $"La batería está al {carga} %: esta transmisión no impide que el equipo se suspenda al cerrar la tapa. Conecta el cargador para que siga.";
                }
                return false;
            }
            _avisadaBateria = false;
            _activas++;
            _frenada = false;
            if (_aplicada)
            {
                TomarSiLiberada();
                return true;
            }
            try { Aplicar(); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Registro.Error("tapa cerrada: no se pudo dejar la tapa en «No hacer nada»", e);
            }
            return true;
        }
    }

    /// <summary>Termina una transmisión que contó. Al terminar la última, la tapa y la suspensión vuelven a como estaban.</summary>
    public void Terminar()
    {
        lock (_cerrojo)
        {
            if (_activas > 0) _activas--;
            if (_activas > 0) return;
            _frenada = false;
            Soltar();
        }
    }

    /// <summary>
    /// Mira la batería (cada pocos segundos mientras se transmite). Con batería baja suelta la tapa y la suspensión de inmediato y
    /// devuelve el aviso para la persona: quien llama detiene las transmisiones que contaron. Null si no hace falta hacer nada.
    /// </summary>
    public string? Revisar()
    {
        lock (_cerrojo)
        {
            if (_activas == 0 || _frenada) return null;
            TomarSiLiberada();
            if (!EsBateriaBaja(_sistema.LeerBateria(), out var carga)) return null;
            _frenada = true;
            _avisadaBateria = true; // este aviso ya lo dice: una transmisión nueva no repite
            Soltar();
            Registro.Anotar($"tapa cerrada: batería al {carga} %: se devuelve la acción de la tapa y se detienen las transmisiones");
            return $"La batería bajó al {carga} %: se detuvieron las transmisiones y la tapa vuelve a suspender el equipo al cerrarla. Conecta el cargador para seguir.";
        }
    }

    /// <summary>
    /// Al arrancar: si un proceso anterior dejó la tapa en «No hacer nada» (lo mataron mientras transmitía), la devuelve. No toca nada
    /// si el dueño de la marca sigue vivo (otra copia del programa transmitiendo).
    /// </summary>
    public void Recuperar()
    {
        lock (_cerrojo)
        {
            if (LeerMarca() is not { } marca) return;
            if (marca.Pid == _pid ? _marca is not null : _procesoVivo(marca.Pid, marca.Inicio)) return;
            DevolverMarcaVieja(marca);
        }
    }

    /// <summary>Al salir: deja todo como estaba aunque queden transmisiones contadas.</summary>
    public void Dispose()
    {
        lock (_cerrojo)
        {
            _activas = 0;
            _frenada = false;
            Soltar();
        }
    }

    // ── Lo que toca el sistema (siempre con el cerrojo tomado) ──────────────────────────────────

    private void Aplicar()
    {
        _sistema.MantenerDespierto(true);
        _aplicada = true; // desde aquí hay algo que soltar, aunque la tapa ya estuviera en «No hacer nada»
        _marca = null;
        _cedida = false;
        _resultado = ResultadoTapa.Ninguno;
        Marca? pendiente = null;
        if (LeerMarca() is { } previa)
        {
            if (previa.Pid != _pid && _procesoVivo(previa.Pid, previa.Inicio))
            {
                // Otra copia es la dueña del cambio: manda ella (y lo devuelve cuando termine). Esta solo pide el equipo despierto y, si
                // la otra deja de estar viva mientras sigue transmitiendo, lo toma (TomarSiLiberada).
                Registro.Anotar("tapa cerrada: otra copia del programa ya cambió la tapa; esta no la toca");
                _cedida = true;
                _resultado = ResultadoTapa.DeOtraCopia;
                return;
            }
            // Una marca vieja (del proceso anterior o de una devolución que falló): se devuelve antes de leer, o el valor «previo» sería el nuestro.
            // Si no se logra, igual se aplica sobre los valores actuales (sin saltarse la función), conservando lo que quedó pendiente.
            if (!DevolverMarcaVieja(previa)) pendiente = LeerMarca();
        }
        if (_sistema.PlanActivo() is not { } plan)
        {
            Registro.Anotar("tapa cerrada: Windows no dice cuál es el plan de energía activo; la tapa se deja como está");
            _resultado = ResultadoTapa.NoSePudo;
            return;
        }
        if (pendiente is not null && pendiente.Plan != plan)
        {
            // Una marca pendiente de OTRO plan (se intentó devolver sobre su propio plan, que no hace falta que esté activo, y no se pudo):
            // no se mezcla ni se pisa, o sus valores originales se perderían. Esta transmisión no cambia nada y la marca vieja queda intacta
            // para que el próximo arranque reintente.
            Registro.Anotar("tapa cerrada: quedó sin devolver la configuración de otro plan de energía; no se cambia la de este plan en esta transmisión");
            _resultado = ResultadoTapa.NoSePudo;
            return;
        }
        var previos = new uint?[Lados.Length];
        var leidos = 0;
        for (var i = 0; i < Lados.Length; i++)
        {
            var v = _sistema.Leer(plan, Lados[i].Ajuste, Lados[i].Enchufado);
            if (v is not null) leidos++;
            // Lo que ya está en «No hacer nada» / «nunca» no es nuestro: no se anota para devolverlo (salvo lo que ya estaba pendiente de devolver).
            previos[i] = v is { } x && x != NoHacerNada ? x : pendiente?.Previo(Lados[i].Ajuste, Lados[i].Enchufado);
        }
        var marca = new Marca(_pid, plan, previos[0], previos[1], previos[2], previos[3], _inicio, pendiente?.Intentos ?? 0);
        if (previos.All(p => p is null))
        {
            if (leidos == 0)
            {
                Registro.Anotar("tapa cerrada: no se pudo leer la configuración de energía de este plan; no se cambia");
                _resultado = ResultadoTapa.NoSePudo;
            }
            else _resultado = ResultadoTapa.YaEstaba;
            return;
        }
        // La marca va antes del cambio: si el proceso muere entre los dos pasos, el siguiente arranque ve qué devolver.
        EscribirMarca(marca);
        _marca = marca;
        var fallos = 0;
        foreach (var (ajuste, enchufado) in Lados)
        {
            if (marca.Previo(ajuste, enchufado) is null) continue;
            if (_sistema.Leer(plan, ajuste, enchufado) == NoHacerNada) continue; // ya estaba (solo seguía pendiente de devolver)
            if (_sistema.Escribir(plan, ajuste, enchufado, NoHacerNada)) continue;
            fallos++;
            Registro.Anotar($"tapa cerrada: Windows no dejó cambiar {ajuste} ({(enchufado ? "enchufado" : "con batería")})");
        }
        _resultado = fallos == 0 ? ResultadoTapa.Cambiada : ResultadoTapa.NoSePudo;
        Reaplicar(plan);
        Registro.Anotar("tapa cerrada: «No hacer nada» y sin suspensión por inactividad mientras se transmite (antes: " + marca.Resumen() + ")");
    }

    /// <summary>Devuelve la tapa y la suspensión a como estaban (si hacía falta). Si no logra devolverlo todo, conserva la marca.</summary>
    private void Soltar()
    {
        if (!_aplicada) return;
        _aplicada = false;
        _cedida = false;
        try { _sistema.MantenerDespierto(false); }
        catch (Exception e) when (e is not OutOfMemoryException) { Registro.Error("tapa cerrada: no se pudo soltar la suspensión", e); }
        // Solo si esta instancia escribió la marca: si no, es de otra copia (o no hay) y no es nuestra para borrar.
        if (_marca is { } marca)
        {
            _marca = null;
            DevolverYBorrar(marca);
        }
    }

    /// <summary>Devuelve lo de una marca que ya no tiene dueño vivo y la borra si todo salió bien. True si quedó resuelta.</summary>
    private bool DevolverMarcaVieja(Marca marca)
    {
        Registro.Anotar("tapa cerrada: quedó la tapa cambiada de una sesión anterior; se devuelve");
        return DevolverYBorrar(marca);
    }

    /// <summary>
    /// Devuelve lo de la marca y la borra si todo salió bien. Una marca que no se puede cumplir no bloquea para siempre: si el plan ya no
    /// existe se descarta; si falla por otra causa se cuentan los intentos en la marca y al <see cref="MaxIntentos"/>.º se descarta,
    /// anotando qué valores no se pudieron devolver. True si la marca quedó resuelta (borrada).
    /// </summary>
    private bool DevolverYBorrar(Marca marca)
    {
        if (!_sistema.ExistePlan(marca.Plan))
        {
            Registro.Anotar($"tapa cerrada: el plan de energía {marca.Plan} ya no existe; se descarta la marca ({marca.Resumen()})");
            BorrarMarca();
            return true;
        }
        bool ok;
        var fallidos = "";
        try { ok = Devolver(marca, out fallidos); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Registro.Error("tapa cerrada: no se pudo devolver la configuración de energía", e);
            ok = false;
            fallidos = "error inesperado";
        }
        if (ok)
        {
            BorrarMarca();
            Registro.Anotar("tapa cerrada: la configuración de energía vuelve a como estaba");
            return true;
        }
        var intentos = marca.Intentos + 1;
        if (intentos >= MaxIntentos)
        {
            Registro.Anotar($"tapa cerrada: tras {intentos} intentos no se pudo devolver ({fallidos}); se descarta la marca");
            BorrarMarca();
            return true;
        }
        EscribirMarca(marca with { Intentos = intentos });
        Registro.Anotar($"tapa cerrada: no se pudo devolver todo ({fallidos}); se conserva la marca (intento {intentos} de {MaxIntentos})");
        return false;
    }

    /// <summary>
    /// Escribe de vuelta lo que había, solo en cada lado (enchufado o batería, tapa o suspensión) que seguía como lo dejamos: si la
    /// persona lo cambió a mano mientras transmitía, es suyo. False si algún lado no se pudo leer o escribir (hay que reintentar).
    /// </summary>
    private bool Devolver(Marca marca, out string fallidos)
    {
        var lista = new List<string>();
        var cambio = false;
        foreach (var (ajuste, enchufado) in Lados)
        {
            if (marca.Previo(ajuste, enchufado) is not { } valor) continue;
            var que = $"{ajuste} {(enchufado ? "enchufado" : "con batería")} = {valor}";
            if (_sistema.Leer(marca.Plan, ajuste, enchufado) is not { } actual) { lista.Add(que + " (no se pudo leer)"); continue; }
            if (actual != NoHacerNada) continue; // otra cosa: no se pisa
            if (_sistema.Escribir(marca.Plan, ajuste, enchufado, valor)) cambio = true;
            else lista.Add(que + " (no se pudo escribir)");
        }
        if (cambio) Reaplicar(marca.Plan);
        fallidos = string.Join("; ", lista);
        return lista.Count == 0;
    }

    /// <summary>
    /// Esta copia dejó que otra (viva) hiciera el cambio. Si esa ya no está viva y esta sigue transmitiendo, aplica y toma la marca
    /// (si la otra terminó bien, ya devolvió todo y se aplica sobre los valores actuales).
    /// </summary>
    private void TomarSiLiberada()
    {
        if (!_cedida) return;
        if (LeerMarca() is { } m && m.Pid != _pid && _procesoVivo(m.Pid, m.Inicio)) return;
        Registro.Anotar("tapa cerrada: la otra copia ya no es dueña del cambio; esta lo toma porque sigue transmitiendo");
        try { Aplicar(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Registro.Error("tapa cerrada: no se pudo tomar el cambio de la otra copia", e);
        }
    }

    /// <summary>Activa el plan para que el cambio tome efecto, pero solo si sigue siendo el activo (si no, activarlo lo cambiaría).</summary>
    private void Reaplicar(Guid plan)
    {
        if (_sistema.PlanActivo() == plan) _sistema.Reaplicar(plan);
    }

    // ── La marca en disco ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Lo que hay que devolver si el programa muere: el dueño, el plan y el valor previo de cada ajuste y lado (null = no se cambió).
    /// </summary>
    internal sealed record Marca(int Pid, Guid Plan, uint? TapaAc, uint? TapaDc, uint? EsperaAc, uint? EsperaDc, long? Inicio = null, int Intentos = 0)
    {
        public uint? Previo(AjusteEnergia ajuste, bool enchufado) => (ajuste, enchufado) switch
        {
            (AjusteEnergia.AccionTapa, true) => TapaAc,
            (AjusteEnergia.AccionTapa, false) => TapaDc,
            (AjusteEnergia.EsperaInactivo, true) => EsperaAc,
            _ => EsperaDc,
        };

        private static string V(uint? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "-";

        public string Resumen() => $"tapa {V(TapaAc)}/{V(TapaDc)}, espera {V(EsperaAc)}/{V(EsperaDc)} (enchufado/batería)";

        public string Texto() =>
            string.Join('\n', Pid.ToString(CultureInfo.InvariantCulture), Plan.ToString("D"),
                "ac=" + V(TapaAc), "dc=" + V(TapaDc), "espera-ac=" + V(EsperaAc), "espera-dc=" + V(EsperaDc),
                "inicio=" + (Inicio?.ToString(CultureInfo.InvariantCulture) ?? "-"), "intentos=" + Intentos.ToString(CultureInfo.InvariantCulture));

        /// <summary>Lee el texto de la marca; null si está dañada. Las líneas de la espera pueden faltar (marcas antiguas).</summary>
        public static Marca? Leer(string[] lineas)
        {
            if (lineas.Length < 4 || !int.TryParse(lineas[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                || !Guid.TryParse(lineas[1].Trim(), out var plan)) return null;
            static bool Valor(string[] lineas, int i, string prefijo, bool obligatoria, out uint? valor)
            {
                valor = null;
                if (i >= lineas.Length) return !obligatoria;
                var linea = lineas[i].Trim();
                if (!linea.StartsWith(prefijo, StringComparison.Ordinal)) return false;
                var texto = linea[prefijo.Length..];
                if (texto == "-") return true;
                if (!uint.TryParse(texto, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return false;
                valor = n;
                return true;
            }
            static long? Entero(string[] lineas, int i, string prefijo)
            {
                if (i >= lineas.Length) return null;
                var linea = lineas[i].Trim();
                return linea.StartsWith(prefijo, StringComparison.Ordinal)
                       && long.TryParse(linea[prefijo.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
            }
            return Valor(lineas, 2, "ac=", true, out var ac) && Valor(lineas, 3, "dc=", true, out var dc)
                   && Valor(lineas, 4, "espera-ac=", false, out var eac) && Valor(lineas, 5, "espera-dc=", false, out var edc)
                ? new Marca(pid, plan, ac, dc, eac, edc, Entero(lineas, 6, "inicio="), (int)(Entero(lineas, 7, "intentos=") ?? 0))
                : null;
        }
    }

    private Marca? LeerMarca()
    {
        try
        {
            if (!File.Exists(_rutaMarca)) return null;
            if (Marca.Leer(File.ReadAllLines(_rutaMarca)) is { } marca) return marca;
            BorrarMarca(); // dañada: no hay a qué volver
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private void EscribirMarca(Marca marca)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_rutaMarca)!);
            File.WriteAllText(_rutaMarca, marca.Texto());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // sin poder escribir la marca se transmite igual; solo se pierde la recuperación tras un cierre brusco
        }
    }

    private void BorrarMarca()
    {
        try { File.Delete(_rutaMarca); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// ¿Ese PID es la misma copia del programa que escribió la marca y sigue corriendo? Existe el PID <b>y</b> su hora de inicio
    /// coincide con la de la marca: tras un apagado brusco otro programa puede haber heredado el mismo número y no cuenta. Si no se
    /// puede leer la hora (acceso denegado: otra sesión o cuenta) se decide por el nombre del proceso, que se lee sin abrirlo; una marca
    /// sin hora (antigua) también se decide por el nombre.
    /// </summary>
    internal static bool DuenoVivo(int pid, long? inicio)
    {
        try
        {
            using var otro = System.Diagnostics.Process.GetProcessById(pid);
            try
            {
                if (otro.HasExited) return false;
                if (inicio is { } esperado and not 0)
                    return Math.Abs(otro.StartTime.ToUniversalTime().Ticks - esperado) < TimeSpan.TicksPerSecond;
            }
            catch (System.ComponentModel.Win32Exception) { } // acceso denegado: se decide por el nombre
            return MismoNombre(otro);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false; // no existe ese proceso
        }
    }

    private static bool MismoNombre(System.Diagnostics.Process otro)
    {
        try
        {
            using var yo = System.Diagnostics.Process.GetCurrentProcess();
            return string.Equals(otro.ProcessName, yo.ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}

/// <summary>
/// <see cref="IEnergiaSistema"/> sobre las funciones de energía de Windows (powrprof y kernel32), sin <c>powercfg.exe</c> ni
/// permisos de administrador: cambia el plan activo del usuario.
/// </summary>
internal sealed class EnergiaDeWindows : IEnergiaSistema
{
    // GUID_SYSTEM_BUTTON_SUBGROUP y GUID_LIDCLOSE_ACTION; GUID_SLEEP_SUBGROUP y GUID_STANDBY_TIMEOUT (Power Policy Settings).
    private static readonly Guid SubgrupoBotones = new("4f971e89-eebd-4455-a8de-9e59040e7347");
    private static readonly Guid AccionTapa = new("5ca83367-6e45-459f-a27b-476b1d01c936");
    private static readonly Guid SubgrupoSuspension = new("238c9fa8-0aad-41ed-83f4-97be242c8f20");
    private static readonly Guid EsperaInactivo = new("29f6c1db-86da-48c5-9fdb-f2b67b1f44da");

    private static (Guid Subgrupo, Guid Ajuste) Guids(AjusteEnergia a) =>
        a == AjusteEnergia.AccionTapa ? (SubgrupoBotones, AccionTapa) : (SubgrupoSuspension, EsperaInactivo);

    private const int PowerRequestSystemRequired = 1;
    private const int PowerRequestExecutionRequired = 3;
    private const uint ContextoCadenaSimple = 0x1; // POWER_REQUEST_CONTEXT_SIMPLE_STRING

    private IntPtr _peticion;
    private readonly object _cerrojo = new();

    public Guid? PlanActivo()
    {
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out var puntero) != 0 || puntero == IntPtr.Zero) return null;
            try { return Marshal.PtrToStructure<Guid>(puntero); }
            finally { LocalFree(puntero); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    public bool ExistePlan(Guid plan)
    {
        const uint AccesoPlanes = 16; // ACCESS_SCHEME
        const uint SinMasElementos = 259; // ERROR_NO_MORE_ITEMS
        var memoria = Marshal.AllocHGlobal(16);
        try
        {
            for (uint i = 0; i < 1000; i++)
            {
                uint tamano = 16;
                var r = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccesoPlanes, i, memoria, ref tamano);
                if (r == SinMasElementos) return false;
                if (r != 0) return true; // no se pudo enumerar: ante la duda, existe
                if (Marshal.PtrToStructure<Guid>(memoria) == plan) return true;
            }
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return true; }
        finally { Marshal.FreeHGlobal(memoria); }
    }

    public uint? Leer(Guid plan, AjusteEnergia ajuste, bool enchufado)
    {
        var (subgrupo, id) = Guids(ajuste);
        try
        {
            var r = enchufado
                ? PowerReadACValueIndex(IntPtr.Zero, ref plan, ref subgrupo, ref id, out var valor)
                : PowerReadDCValueIndex(IntPtr.Zero, ref plan, ref subgrupo, ref id, out valor);
            return r == 0 ? valor : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    public bool Escribir(Guid plan, AjusteEnergia ajuste, bool enchufado, uint valor)
    {
        var (subgrupo, id) = Guids(ajuste);
        try
        {
            var r = enchufado
                ? PowerWriteACValueIndex(IntPtr.Zero, ref plan, ref subgrupo, ref id, valor)
                : PowerWriteDCValueIndex(IntPtr.Zero, ref plan, ref subgrupo, ref id, valor);
            if (r != 0) Registro.Anotar($"tapa cerrada: escribir {ajuste} falló con el código {r}");
            return r == 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    public void Reaplicar(Guid plan)
    {
        try
        {
            var r = PowerSetActiveScheme(IntPtr.Zero, ref plan);
            if (r != 0) Registro.Anotar($"tapa cerrada: activar el plan de nuevo falló con el código {r}");
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    /// <summary>
    /// Una petición de energía «el sistema se necesita» (<c>PowerCreateRequest</c>): a diferencia de <c>SetThreadExecutionState</c>
    /// no depende de un hilo vivo, y se ve en <c>powercfg /requests</c> con su motivo. No pide la pantalla: puede apagarse.
    /// </summary>
    public void MantenerDespierto(bool activo)
    {
        lock (_cerrojo)
        {
            try
            {
                if (activo && _peticion == IntPtr.Zero)
                {
                    var contexto = new ContextoPeticion { Version = 0, Flags = ContextoCadenaSimple, Motivo = "Pantalla TV está transmitiendo a la tele" };
                    var h = PowerCreateRequest(ref contexto);
                    if (h == IntPtr.Zero || h == new IntPtr(-1)) return;
                    if (!PowerSetRequest(h, PowerRequestSystemRequired)) { CloseHandle(h); return; }
                    // Con «Modo de espera moderno» (S0) Windows congela los programas de escritorio al apagarse la pantalla (la tapa
                    // cerrada la apaga): «ejecución requerida» los exime. Si el sistema no la admite, queda la del sistema.
                    PowerSetRequest(h, PowerRequestExecutionRequired);
                    _peticion = h;
                }
                else if (!activo && _peticion != IntPtr.Zero)
                {
                    PowerClearRequest(_peticion, PowerRequestSystemRequired);
                    PowerClearRequest(_peticion, PowerRequestExecutionRequired);
                    CloseHandle(_peticion);
                    _peticion = IntPtr.Zero;
                }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        }
    }

    public Bateria LeerBateria()
    {
        try
        {
            if (!GetSystemPowerStatus(out var s)) return new Bateria(false, null);
            // BatteryFlag 128 = sin batería; 255 = no se sabe. ACLineStatus 0 = sin enchufar, 1 = enchufado, 255 = no se sabe.
            var conBateria = s.ACLineStatus == 0 && s.BatteryFlag is not (128 or 255);
            return new Bateria(conBateria, s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : null);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return new Bateria(false, null); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ContextoPeticion
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Motivo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EstadoEnergia
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr raiz, out IntPtr plan);

    [DllImport("powrprof.dll")]
    private static extern uint PowerEnumerate(IntPtr raiz, IntPtr plan, IntPtr subgrupo, uint acceso, uint indice, IntPtr buffer, ref uint tamano);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr raiz, ref Guid plan);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr raiz, ref Guid plan, ref Guid subgrupo, ref Guid ajuste, out uint valor);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr raiz, ref Guid plan, ref Guid subgrupo, ref Guid ajuste, out uint valor);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(IntPtr raiz, ref Guid plan, ref Guid subgrupo, ref Guid ajuste, uint valor);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteDCValueIndex(IntPtr raiz, ref Guid plan, ref Guid subgrupo, ref Guid ajuste, uint valor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memoria);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ContextoPeticion contexto);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(IntPtr peticion, int tipo);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(IntPtr peticion, int tipo);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr manejador);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out EstadoEnergia estado);
}
