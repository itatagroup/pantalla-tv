using System.Net;

namespace PantallaTv.Emisor.Tests;

/// <summary>Un Windows de mentira: un plan de energía con la acción de la tapa y la espera de suspensión, la batería y lo que se le pidió.</summary>
internal sealed class EnergiaFalsa : IEnergiaSistema
{
    public Guid Plan { get; set; } = Guid.NewGuid();
    public uint? Ac { get; set; } = 1; // tapa: suspender
    public uint? Dc { get; set; } = 1;
    public uint? EspAc { get; set; } = 1800; // suspender tras 30 min
    public uint? EspDc { get; set; } = 300;
    public Bateria Bat { get; set; } = new(false, null);
    public bool Despierto { get; private set; }
    public int Reaplicaciones { get; private set; }
    public bool RechazaEscribir { get; set; }
    public bool NoSeLee { get; set; }
    public List<string> Escrituras { get; } = [];

    public Guid? PlanActivo() => Plan;
    public Guid? OtroPlanExiste { get; set; }
    public bool ExistePlan(Guid plan) => plan == Plan || plan == OtroPlanExiste;

    public uint? Leer(Guid plan, AjusteEnergia ajuste, bool enchufado)
    {
        if (plan != Plan || NoSeLee) return null;
        return (ajuste, enchufado) switch
        {
            (AjusteEnergia.AccionTapa, true) => Ac, (AjusteEnergia.AccionTapa, false) => Dc,
            (_, true) => EspAc, _ => EspDc,
        };
    }

    public bool Escribir(Guid plan, AjusteEnergia ajuste, bool enchufado, uint valor)
    {
        if (RechazaEscribir || plan != Plan) return false;
        switch (ajuste, enchufado)
        {
            case (AjusteEnergia.AccionTapa, true): Ac = valor; break;
            case (AjusteEnergia.AccionTapa, false): Dc = valor; break;
            case (_, true): EspAc = valor; break;
            default: EspDc = valor; break;
        }
        Escrituras.Add($"{(ajuste == AjusteEnergia.AccionTapa ? "" : "e")}{(enchufado ? "ac" : "dc")}={valor}");
        return true;
    }

    public void Reaplicar(Guid plan) => Reaplicaciones++;
    public void MantenerDespierto(bool activo) => Despierto = activo;
    public Bateria LeerBateria() => Bat;
}

internal static class EnergiaTapaPruebas
{
    /// <summary>Empieza una transmisión sin mirar el aviso (la mayoría de las pruebas no lo necesitan).</summary>
    public static bool Empezar(this EnergiaTapa tapa) => tapa.Empezar(out _);
}

/// <summary>Lo que hace <see cref="EnergiaTapa"/> con la tapa y la suspensión, sin tocar el plan de energía de verdad.</summary>
public sealed class EnergiaTapaTests : IDisposable
{
    private readonly string _carpeta = Directory.CreateTempSubdirectory("pantallatv-tapa-").FullName;
    private readonly EnergiaFalsa _win = new();
    private string Marca => Path.Combine(_carpeta, "tapa-cerrada.marca");

    public void Dispose() => Directory.Delete(_carpeta, recursive: true);

    private EnergiaTapa Nueva(int pid = 100, Func<int, bool>? vivo = null) => new(_win, Marca, pid, vivo ?? (_ => false));

    [Fact]
    public void Aplica_al_empezar_y_restaura_al_terminar()
    {
        using var tapa = Nueva();

        tapa.Empezar();

        Assert.Equal(EnergiaTapa.NoHacerNada, _win.Ac);
        Assert.Equal(EnergiaTapa.NoHacerNada, _win.Dc);
        Assert.True(_win.Despierto);
        Assert.True(File.Exists(Marca));
        Assert.True(_win.Reaplicaciones > 0); // sin reactivar el plan el cambio no toma efecto

        tapa.Terminar();

        Assert.Equal(1u, _win.Ac);
        Assert.Equal(1u, _win.Dc);
        Assert.False(_win.Despierto);
        Assert.False(File.Exists(Marca));
    }

    [Fact]
    public void Restaura_los_valores_distintos_de_cada_lado()
    {
        _win.Ac = 1;
        _win.Dc = 3;
        using var tapa = Nueva();

        tapa.Empezar();
        tapa.Terminar();

        Assert.Equal(1u, _win.Ac);
        Assert.Equal(3u, _win.Dc);
    }

    [Fact]
    public void Con_dos_transmisiones_se_restaura_solo_al_detener_la_ultima()
    {
        using var tapa = Nueva();

        tapa.Empezar();
        tapa.Empezar();
        Assert.Equal(2, tapa.Activas);
        tapa.Terminar();

        Assert.Equal(EnergiaTapa.NoHacerNada, _win.Ac); // la otra sigue transmitiendo
        Assert.True(_win.Despierto);
        Assert.Equal(4, _win.Escrituras.Count); // la segunda no volvió a escribir: ya estaba aplicada (tapa y espera, enchufado y batería)

        tapa.Terminar();

        Assert.Equal(1u, _win.Ac);
        Assert.Equal(1u, _win.Dc);
        Assert.False(_win.Despierto);
    }

    [Fact]
    public void Lo_que_ya_estaba_en_no_hacer_nada_no_se_toca_ni_se_cambia_al_volver()
    {
        _win.Ac = 0; // la persona ya lo tenía así enchufado
        _win.Dc = 1;
        using var tapa = Nueva();

        tapa.Empezar();
        tapa.Terminar();

        Assert.Equal(0u, _win.Ac);
        Assert.Equal(1u, _win.Dc);
        Assert.Equal(["dc=0", "dc=1"], _win.Escrituras.Where(e => !e.StartsWith('e'))); // de la tapa, solo el lado que cambió
    }

    [Fact]
    public void Si_ya_esta_todo_en_no_hacer_nada_solo_mantiene_el_equipo_despierto()
    {
        _win.Ac = 0;
        _win.Dc = 0;
        _win.EspAc = 0;
        _win.EspDc = 0;
        using var tapa = Nueva();

        tapa.Empezar();

        Assert.Empty(_win.Escrituras);
        Assert.False(File.Exists(Marca));
        Assert.True(_win.Despierto);

        tapa.Terminar();

        Assert.False(_win.Despierto);
        Assert.Empty(_win.Escrituras);
    }

    [Fact]
    public void Si_la_persona_cambio_la_tapa_a_mano_mientras_transmitia_no_se_pisa()
    {
        using var tapa = Nueva();
        tapa.Empezar();
        _win.Ac = 2; // la dejó en «Hibernar» a mano; con batería sigue como la pusimos

        tapa.Terminar();

        Assert.Equal(2u, _win.Ac);
        Assert.Equal(1u, _win.Dc);
        Assert.False(File.Exists(Marca));
    }

    [Fact]
    public void Tras_un_cierre_brusco_el_siguiente_arranque_restaura()
    {
        _win.Ac = 1;
        _win.Dc = 2;
        var primera = Nueva(pid: 100);
        primera.Empezar();
        // El proceso muere aquí: no hay Terminar ni Dispose, queda la marca y el plan cambiado.
        Assert.Equal(0u, _win.Ac);
        Assert.Contains("100", File.ReadAllLines(Marca)[0]);

        using var siguiente = Nueva(pid: 200, vivo: _ => false);
        siguiente.Recuperar();

        Assert.Equal(1u, _win.Ac);
        Assert.Equal(2u, _win.Dc);
        Assert.False(File.Exists(Marca));
    }

    [Fact]
    public void La_recuperacion_no_toca_nada_si_el_dueno_de_la_marca_sigue_vivo()
    {
        var otra = Nueva(pid: 100);
        otra.Empezar();

        using var siguiente = Nueva(pid: 200, vivo: pid => pid == 100);
        siguiente.Recuperar();

        Assert.Equal(0u, _win.Ac); // la otra copia sigue transmitiendo
        Assert.True(File.Exists(Marca));
    }

    [Fact]
    public void La_recuperacion_respeta_un_cambio_manual_y_sin_marca_no_hace_nada()
    {
        using (var sinMarca = Nueva()) sinMarca.Recuperar();
        Assert.Empty(_win.Escrituras);

        var primera = Nueva(pid: 100);
        primera.Empezar();
        _win.Dc = 3; // la persona lo cambió antes de que arrancara el programa de nuevo
        using var siguiente = Nueva(pid: 200);
        siguiente.Recuperar();

        Assert.Equal(1u, _win.Ac);
        Assert.Equal(3u, _win.Dc);
        Assert.False(File.Exists(Marca));
    }

    [Fact]
    public void Una_marca_danada_se_descarta_sin_tocar_el_plan()
    {
        File.WriteAllText(Marca, "esto no es una marca");
        using var tapa = Nueva();

        tapa.Recuperar();

        Assert.Empty(_win.Escrituras);
        Assert.False(File.Exists(Marca));
    }

    [Fact]
    public void Si_Windows_no_deja_escribir_no_rompe_y_al_volver_respeta_lo_que_haya()
    {
        _win.RechazaEscribir = true;
        using var tapa = Nueva();

        tapa.Empezar(); // no lanza
        tapa.Terminar();

        Assert.Equal(1u, _win.Ac); // nunca cambió
        Assert.Equal(1u, _win.Dc);
    }

    [Fact]
    public void Con_bateria_por_debajo_del_umbral_suelta_todo_y_avisa()
    {
        _win.Bat = new Bateria(true, 40);
        using var tapa = Nueva();
        tapa.Empezar();
        Assert.Null(tapa.Revisar()); // 40 %: sigue

        _win.Bat = new Bateria(true, 14);
        var aviso = tapa.Revisar();

        Assert.NotNull(aviso);
        Assert.Contains("14 %", aviso);
        Assert.Equal(1u, _win.Ac); // el equipo vuelve a suspenderse al cerrar la tapa
        Assert.Equal(1u, _win.Dc);
        Assert.False(_win.Despierto);
        Assert.False(File.Exists(Marca));
        Assert.Null(tapa.Revisar()); // el aviso sale una sola vez

        tapa.Terminar(); // la transmisión que se detuvo termina después: no hay que restaurar dos veces
        Assert.Equal(1u, _win.Ac);
    }

    [Theory]
    [InlineData(15, true)]
    [InlineData(16, false)]
    [InlineData(100, false)]
    public void El_umbral_de_bateria_es_15_por_ciento_o_menos(int porcentaje, bool debeFrenar)
    {
        using var tapa = Nueva();
        tapa.Empezar(); // con la carga bien: cuenta
        _win.Bat = new Bateria(true, porcentaje);

        Assert.Equal(debeFrenar, tapa.Revisar() is not null);
    }

    [Fact]
    public void Enchufado_o_sin_dato_de_bateria_no_se_detiene()
    {
        using var tapa = Nueva();
        tapa.Empezar();

        _win.Bat = new Bateria(false, 5); // enchufado cargando
        Assert.Null(tapa.Revisar());
        _win.Bat = new Bateria(true, null); // Windows no dice cuánta queda
        Assert.Null(tapa.Revisar());
        Assert.Equal(EnergiaTapa.NoHacerNada, _win.Ac);
    }

    [Fact]
    public void Sin_transmitir_la_bateria_no_importa()
    {
        _win.Bat = new Bateria(true, 3);
        using var tapa = Nueva();

        Assert.Null(tapa.Revisar());
    }

    [Fact]
    public void Dispose_deja_todo_como_estaba_aunque_queden_transmisiones_contadas()
    {
        var tapa = Nueva();
        tapa.Empezar();
        tapa.Empezar();

        tapa.Dispose();

        Assert.Equal(1u, _win.Ac);
        Assert.False(_win.Despierto);
        Assert.False(File.Exists(Marca));
    }

    [Fact]
    public void Tambien_pone_la_suspension_por_inactividad_en_nunca_y_la_devuelve()
    {
        _win.EspAc = 1800;
        _win.EspDc = 300;
        using var tapa = Nueva();

        tapa.Empezar();

        Assert.Equal(0u, _win.EspAc);
        Assert.Equal(0u, _win.EspDc);

        tapa.Terminar();

        Assert.Equal(1800u, _win.EspAc);
        Assert.Equal(300u, _win.EspDc);
    }

    [Fact]
    public void Un_cambio_manual_de_la_espera_tampoco_se_pisa_y_la_marca_guarda_ambos_ajustes()
    {
        using var tapa = Nueva();
        tapa.Empezar();
        var marca = EnergiaTapa.Marca.Leer(File.ReadAllLines(Marca));
        Assert.Equal(1800u, marca!.EsperaAc);
        _win.EspDc = 900; // la persona la cambió a mano

        tapa.Terminar();

        Assert.Equal(1800u, _win.EspAc);
        Assert.Equal(900u, _win.EspDc);
    }

    [Fact]
    public void Terminar_sin_haber_escrito_la_marca_no_borra_la_de_otra_copia()
    {
        var duena = Nueva(pid: 100);
        duena.Empezar();
        Assert.True(File.Exists(Marca));

        using var otra = new EnergiaTapa(_win, Marca, 200, pid => pid == 100); // el dueño sigue vivo
        otra.Empezar();
        otra.Terminar();

        Assert.True(File.Exists(Marca)); // la marca es de la otra
        Assert.Equal(0u, _win.Ac);       // y la otra no restauró nada
        Assert.Equal(100, EnergiaTapa.Marca.Leer(File.ReadAllLines(Marca))!.Pid);
    }

    [Fact]
    public void Si_otra_copia_viva_ya_cambio_la_tapa_esta_no_aplica_pero_pide_el_equipo_despierto()
    {
        var duena = Nueva(pid: 100);
        duena.Empezar();
        var antes = _win.Escrituras.Count;

        using var otra = new EnergiaTapa(_win, Marca, 200, pid => pid == 100);
        otra.Empezar();

        Assert.Equal(antes, _win.Escrituras.Count);
        Assert.True(_win.Despierto);
    }

    [Fact]
    public void Si_la_restauracion_falla_se_conserva_la_marca_y_el_siguiente_arranque_reintenta()
    {
        var primera = Nueva(pid: 100);
        primera.Empezar();
        _win.RechazaEscribir = true; // Windows rechaza la devolución

        primera.Terminar();

        Assert.True(File.Exists(Marca));
        Assert.Equal(0u, _win.Ac);

        _win.RechazaEscribir = false;
        using var siguiente = Nueva(pid: 200);
        siguiente.Recuperar();

        Assert.Equal(1u, _win.Ac);
        Assert.False(File.Exists(Marca));
    }

    [Fact]
    public void Si_no_se_puede_leer_al_devolver_se_conserva_la_marca()
    {
        var primera = Nueva(pid: 100);
        primera.Empezar();
        _win.NoSeLee = true;

        primera.Terminar();

        Assert.True(File.Exists(Marca));
    }

    [Fact]
    public void Una_marca_vieja_se_devuelve_antes_de_aplicar_y_no_se_pierde_el_valor_original()
    {
        var muerta = Nueva(pid: 100);
        muerta.Empezar(); // muere sin devolver: la tapa quedó en 0, la marca guarda el 1

        using var nueva = Nueva(pid: 200); // sin llamar a Recuperar: Aplicar lo hace solo
        nueva.Empezar();
        nueva.Terminar();

        Assert.Equal(1u, _win.Ac);
        Assert.Equal(1u, _win.Dc);
    }

    [Fact]
    public void Con_bateria_baja_una_transmision_nueva_no_cuenta_ni_toca_la_tapa_y_avisa_una_sola_vez()
    {
        _win.Bat = new Bateria(true, 10);
        using var tapa = Nueva();

        var cuenta1 = tapa.Empezar(out var aviso1);
        var cuenta2 = tapa.Empezar(out var aviso2);

        Assert.False(cuenta1);
        Assert.False(cuenta2);
        Assert.Contains("10 %", aviso1);
        Assert.Null(aviso2);
        Assert.Equal(0, tapa.Activas);
        Assert.Empty(_win.Escrituras);
        Assert.False(_win.Despierto);

        _win.Bat = new Bateria(false, 10); // enchufó el cargador
        Assert.True(tapa.Empezar(out _));
        Assert.Equal(0u, _win.Ac);
    }

    [Fact]
    public void DuenoVivo_exige_que_coincida_la_hora_de_inicio_y_distingue_un_PID_reutilizado()
    {
        using var yo = System.Diagnostics.Process.GetCurrentProcess();
        var inicio = yo.StartTime.ToUniversalTime().Ticks;

        Assert.True(EnergiaTapa.DuenoVivo(Environment.ProcessId, inicio));
        Assert.False(EnergiaTapa.DuenoVivo(Environment.ProcessId, inicio - TimeSpan.FromHours(3).Ticks)); // otro programa con el mismo PID
        Assert.True(EnergiaTapa.DuenoVivo(Environment.ProcessId, null)); // marca sin hora: por el nombre
        Assert.False(EnergiaTapa.DuenoVivo(int.MaxValue - 7, inicio));
    }

    [Fact]
    public void Un_plan_borrado_descarta_la_marca_sin_bloquear()
    {
        var primera = Nueva(pid: 100);
        primera.Empezar();
        _win.Plan = Guid.NewGuid(); // el plan de la marca ya no existe

        primera.Terminar();

        Assert.False(File.Exists(Marca));
    }

    [Fact]
    public void Una_devolucion_que_siempre_falla_se_abandona_al_tercer_intento()
    {
        var primera = Nueva(pid: 100);
        primera.Empezar();
        _win.RechazaEscribir = true;

        primera.Terminar(); // intento 1
        Assert.Equal(1, EnergiaTapa.Marca.Leer(File.ReadAllLines(Marca))!.Intentos);
        using (var b = Nueva(pid: 200)) b.Recuperar(); // intento 2
        Assert.Equal(2, EnergiaTapa.Marca.Leer(File.ReadAllLines(Marca))!.Intentos);
        using (var c = Nueva(pid: 300)) c.Recuperar(); // intento 3: se descarta

        Assert.False(File.Exists(Marca));
    }

    [Fact]
    public void Una_marca_vieja_que_no_se_puede_devolver_no_impide_aplicar_y_conserva_lo_pendiente()
    {
        var muerta = Nueva(pid: 100);
        muerta.Empezar(); // muere: la tapa quedó en 0 y la marca guarda el 1
        _win.RechazaEscribir = true;

        using var nueva = Nueva(pid: 200);
        nueva.Empezar(); // intenta devolver la vieja (falla) y aplica igual

        Assert.True(nueva.Aplicada);
        var marca = EnergiaTapa.Marca.Leer(File.ReadAllLines(Marca))!;
        Assert.Equal(200, marca.Pid);
        Assert.Equal(1u, marca.TapaAc); // lo pendiente de la marca vieja no se pierde
        Assert.Equal(1, marca.Intentos);

        _win.RechazaEscribir = false;
        nueva.Terminar();

        Assert.Equal(1u, _win.Ac);
        Assert.Equal(1u, _win.Dc);
        Assert.False(File.Exists(Marca));
    }

    [Fact]
    public void Una_marca_pendiente_de_otro_plan_no_se_pisa_y_esa_transmision_no_cambia_nada()
    {
        var muerta = Nueva(pid: 100);
        muerta.Empezar(); // la tapa del plan A quedó en 0 y la marca guarda el 1
        var planA = _win.Plan;
        _win.RechazaEscribir = true; // no se puede devolver
        _win.Plan = Guid.NewGuid();  // el plan activo ahora es otro (existe y es distinto)
        _win.OtroPlanExiste = planA;

        var escrituras = _win.Escrituras.Count;
        using var nueva = Nueva(pid: 200);
        nueva.Empezar();

        Assert.Equal(ResultadoTapa.NoSePudo, nueva.Resultado);
        var marca = EnergiaTapa.Marca.Leer(File.ReadAllLines(Marca))!;
        Assert.Equal(planA, marca.Plan); // la marca vieja sigue intacta (salvo el intento)
        Assert.Equal(1u, marca.TapaAc);
        Assert.Equal(100, marca.Pid);
        Assert.Equal(escrituras, _win.Escrituras.Count); // el plan nuevo no se tocó
        nueva.Terminar();
        Assert.Equal(planA, EnergiaTapa.Marca.Leer(File.ReadAllLines(Marca))!.Plan);
    }

    [Fact]
    public void La_copia_que_no_es_duena_toma_el_cambio_si_el_dueno_deja_de_estar_vivo_y_ella_sigue_transmitiendo()
    {
        var duenaViva = true;
        var duena = Nueva(pid: 100);
        duena.Empezar();
        using var otra = new EnergiaTapa(_win, Marca, 200, pid => pid == 100 && duenaViva);
        otra.Empezar();
        Assert.Equal(ResultadoTapa.DeOtraCopia, otra.Resultado);
        Assert.Null(otra.Revisar()); // la dueña sigue viva: no hace nada
        Assert.Equal(100, EnergiaTapa.Marca.Leer(File.ReadAllLines(Marca))!.Pid);

        duenaViva = false; // la dueña murió sin devolver
        otra.Revisar();

        Assert.Equal(200, EnergiaTapa.Marca.Leer(File.ReadAllLines(Marca))!.Pid);
        Assert.Equal(0u, _win.Ac); // sigue sin suspender
        otra.Terminar();
        Assert.Equal(1u, _win.Ac);  // y al terminar devuelve lo de la dueña
        Assert.Equal(1800u, _win.EspAc);
        Assert.False(File.Exists(Marca));
    }

    [Fact]
    public void El_resultado_dice_si_el_cambio_quedo_hecho()
    {
        using (var t = Nueva()) { t.Empezar(); Assert.Equal(ResultadoTapa.Cambiada, t.Resultado); }

        _win.Ac = _win.Dc = _win.EspAc = _win.EspDc = 0;
        using (var t = Nueva()) { t.Empezar(); Assert.Equal(ResultadoTapa.YaEstaba, t.Resultado); }

        _win.Ac = _win.Dc = 1;
        _win.EspAc = _win.EspDc = 1800;
        _win.RechazaEscribir = true;
        using (var t = Nueva()) { t.Empezar(); Assert.Equal(ResultadoTapa.NoSePudo, t.Resultado); }

        _win.RechazaEscribir = false;
        _win.NoSeLee = true;
        using (var t = Nueva()) { t.Empezar(); Assert.Equal(ResultadoTapa.NoSePudo, t.Resultado); }
    }

    [Fact]
    public void La_marca_se_escribe_y_se_lee_igual()
    {
        var marca = new EnergiaTapa.Marca(4321, Guid.NewGuid(), 1, null, 1800, 300);

        var leida = EnergiaTapa.Marca.Leer(marca.Texto().Split('\n'));

        Assert.Equal(marca, leida);
        Assert.Null(EnergiaTapa.Marca.Leer(["1", "no-es-un-guid", "ac=1", "dc=1"]));
        Assert.NotNull(EnergiaTapa.Marca.Leer(["1", Guid.NewGuid().ToString(), "ac=1", "dc=-"])); // sin las líneas de la espera (marca antigua)
        var conInicio = new EnergiaTapa.Marca(7, Guid.NewGuid(), 1, 1, 1800, 300, 638_000_000_000_000_000, 2);
        Assert.Equal(conInicio, EnergiaTapa.Marca.Leer(conInicio.Texto().Split('\n')));
        Assert.Null(EnergiaTapa.Marca.Leer(["1", Guid.NewGuid().ToString(), "ac=x", "dc=1"]));
    }
}

/// <summary>Cómo usa <see cref="Mando"/> la tapa: con la casilla marcada la cuenta cada transmisión; apagada, no toca nada.</summary>
public sealed class MandoTapaTests : IDisposable
{
    private readonly string _carpeta = Directory.CreateTempSubdirectory("pantallatv-mandotapa-").FullName;
    private readonly EnergiaFalsa _win = new();
    private readonly Queue<EmisionFalsa> _falsas = new();
    private readonly List<(string Texto, ToolTipIcon Icono)> _avisos = [];

    public void Dispose() => Directory.Delete(_carpeta, recursive: true);

    private static readonly Receptor Sala = new("Sala", IPAddress.Parse("10.0.0.20"), Protocolo.PuertoTcp);
    private static readonly Receptor Pieza = new("Pieza", IPAddress.Parse("10.0.0.30"), Protocolo.PuertoTcp);

    private Mando Nuevo(bool casilla = true)
    {
        var ajustes = Ajustes.Cargar(Path.Combine(_carpeta, "ajustes.json"));
        ajustes.ConAudio = false;
        ajustes.Reconectar = false;
        ajustes.SeguirConTapaCerrada = casilla;
        var mando = new Mando(ajustes, new ContextoInmediato(), () => [Sala, Pieza])
        {
            Tapa = new EnergiaTapa(_win, Path.Combine(_carpeta, "tapa.marca"), 100, _ => false),
            FabricaEmision = () => { var e = new EmisionFalsa(); _falsas.Enqueue(e); return e; },
            Preparador = (nombre, _, _) =>
                new Monitores.Preparado(new Monitor(0, nombre ?? @"\\.\DISPLAYPRINCIPAL", 1920, 1080, true, 0, 0, "AMD"), () => { }),
        };
        mando.Aviso += (t, i) => _avisos.Add((t, i));
        return mando;
    }

    private async Task<EmisionFalsa> Iniciar(Mando mando, Receptor tv, string pantalla)
    {
        Assert.True(mando.Iniciar(tv, pantalla));
        var emision = _falsas.ToArray()[^1];
        await emision.Empezo.WaitAsync(TimeSpan.FromSeconds(10));
        return emision;
    }

    private static async Task Esperar(Func<bool> condicion, string que)
    {
        var limite = DateTime.UtcNow.AddSeconds(10);
        while (!condicion())
        {
            Assert.True(DateTime.UtcNow < limite, "no pasó: " + que);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Con_la_casilla_marcada_la_tapa_se_cambia_mientras_se_transmite_y_se_devuelve_al_detener()
    {
        using var mando = Nuevo();

        await Iniciar(mando, Sala, "virtual");
        await Iniciar(mando, Pieza, "virtual2");
        Assert.Equal(EnergiaTapa.NoHacerNada, _win.Ac);

        mando.Detener(mando.Transmisiones[0]);
        await Esperar(() => mando.Transmisiones.Count == 1, "salió la primera");
        Assert.Equal(EnergiaTapa.NoHacerNada, _win.Ac); // la otra sigue

        mando.Detener();
        await Esperar(() => !mando.Transmitiendo && mando.Tapa!.Activas == 0, "terminó la última");
        Assert.Equal(1u, _win.Ac);
        Assert.Equal(1u, _win.Dc);
        Assert.False(_win.Despierto);
    }

    [Fact]
    public async Task Con_la_casilla_apagada_no_se_toca_la_energia()
    {
        using var mando = Nuevo(casilla: false);

        await Iniciar(mando, Sala, "virtual");

        Assert.Empty(_win.Escrituras);
        Assert.False(_win.Despierto);
        Assert.Equal(0, mando.Tapa!.Activas);
        mando.Detener();
        await Esperar(() => !mando.Transmitiendo, "terminó");
        Assert.Empty(_win.Escrituras);
    }

    [Fact]
    public async Task Con_bateria_baja_se_detienen_las_transmisiones_se_devuelve_la_tapa_y_se_avisa()
    {
        using var mando = Nuevo();
        await Iniciar(mando, Sala, "virtual");
        await Iniciar(mando, Pieza, "virtual2");
        _win.Bat = new Bateria(true, 14);

        mando.RevisarEnergia();

        await Esperar(() => !mando.Transmitiendo, "se detuvieron");
        Assert.Equal(1u, _win.Ac);
        Assert.Equal(1u, _win.Dc);
        Assert.Contains(_avisos, a => a.Texto.Contains("14 %") && a.Icono == ToolTipIcon.Warning);
    }

    [Fact]
    public async Task Con_bateria_baja_solo_se_detienen_las_que_contaron_y_la_nueva_transmite_sin_tocar_la_tapa()
    {
        using var mando = Nuevo();
        await Iniciar(mando, Sala, "virtual"); // cuenta (batería bien)
        _win.Bat = new Bateria(true, 12);
        await Iniciar(mando, Pieza, "virtual2"); // empieza con la batería ya baja: no cuenta
        Assert.Contains(_avisos, a => a.Texto.Contains("12 %") && a.Texto.Contains("no impide"));

        mando.RevisarEnergia();

        await Esperar(() => mando.Transmisiones.Count(t => t.EnCurso) == 1, "solo se detuvo la primera");
        Assert.True(mando.Transmisiones.Single(t => t.EnCurso).Receptor == Pieza);
        Assert.Equal(1u, _win.Ac); // la tapa volvió a suspender
        var avisosAntes = _avisos.Count;

        mando.RevisarEnergia(); // no corta cada 15 s
        Assert.Equal(avisosAntes, _avisos.Count);
        Assert.True(mando.Transmitiendo);
        mando.Detener();
    }

    [Fact]
    public async Task Con_bateria_suficiente_la_revision_no_detiene_nada()
    {
        using var mando = Nuevo();
        await Iniciar(mando, Sala, "virtual");
        _win.Bat = new Bateria(true, 60);

        mando.RevisarEnergia();

        Assert.True(mando.Transmitiendo);
        Assert.Equal(EnergiaTapa.NoHacerNada, _win.Ac);
        mando.Detener();
    }

    [Fact]
    public void La_casilla_viene_marcada_por_defecto_y_se_guarda()
    {
        var ruta = Path.Combine(_carpeta, "otros.json");
        var ajustes = Ajustes.Cargar(ruta);
        Assert.True(ajustes.SeguirConTapaCerrada);

        ajustes.SeguirConTapaCerrada = false;
        ajustes.Guardar();

        Assert.False(Ajustes.Cargar(ruta).SeguirConTapaCerrada);
    }
}
