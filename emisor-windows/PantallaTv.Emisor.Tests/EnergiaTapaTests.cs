using System.Net;

namespace PantallaTv.Emisor.Tests;

/// <summary>Un Windows de mentira: un plan de energía con la acción de la tapa guardada, la batería y lo que se le pidió.</summary>
internal sealed class EnergiaFalsa : IEnergiaSistema
{
    public Guid Plan { get; set; } = Guid.NewGuid();
    public uint? Ac { get; set; } = 1; // suspender
    public uint? Dc { get; set; } = 1;
    public Bateria Bat { get; set; } = new(false, null);
    public bool Despierto { get; private set; }
    public int Reaplicaciones { get; private set; }
    public bool RechazaEscribir { get; set; }
    public List<string> Escrituras { get; } = [];

    public Guid? PlanActivo() => Plan;
    public uint? LeerTapa(Guid plan, bool enchufado) => plan == Plan ? (enchufado ? Ac : Dc) : null;

    public bool EscribirTapa(Guid plan, bool enchufado, uint accion)
    {
        if (RechazaEscribir || plan != Plan) return false;
        if (enchufado) Ac = accion; else Dc = accion;
        Escrituras.Add($"{(enchufado ? "ac" : "dc")}={accion}");
        return true;
    }

    public void Reaplicar(Guid plan) => Reaplicaciones++;
    public void MantenerDespierto(bool activo) => Despierto = activo;
    public Bateria LeerBateria() => Bat;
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
        Assert.Equal(2, _win.Escrituras.Count); // la segunda no volvió a escribir: ya estaba aplicada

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
        Assert.Equal(["dc=0", "dc=1"], _win.Escrituras); // solo el lado que cambió
    }

    [Fact]
    public void Si_ya_esta_todo_en_no_hacer_nada_solo_mantiene_el_equipo_despierto()
    {
        _win.Ac = 0;
        _win.Dc = 0;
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
        _win.Bat = new Bateria(true, porcentaje);
        using var tapa = Nueva();
        tapa.Empezar();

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
    public void La_marca_se_escribe_y_se_lee_igual()
    {
        var marca = new EnergiaTapa.Marca(4321, Guid.NewGuid(), 1, null);

        var leida = EnergiaTapa.Marca.Leer(marca.Texto().Split('\n'));

        Assert.Equal(marca, leida);
        Assert.Null(EnergiaTapa.Marca.Leer(["1", "no-es-un-guid", "ac=1", "dc=1"]));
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
