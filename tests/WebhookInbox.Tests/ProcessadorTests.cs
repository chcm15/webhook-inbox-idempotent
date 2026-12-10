using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WebhookInbox.Inbox;
using WebhookInbox.Processamento;

namespace WebhookInbox.Tests;

public sealed class ProcessadorTests : IDisposable
{
    private readonly FalhaControlada _falha = new();
    private readonly WebhookFactory _app;
    private readonly HttpClient _http;

    public ProcessadorTests()
    {
        _app = new WebhookFactory();
        _app.ManipuladoresExtras.Add(_falha);
        _http = _app.CreateClient();
    }

    public void Dispose()
    {
        _http.Dispose();
        _app.Dispose();
    }

    private async Task EnviarAsync(string corpo, string id)
    {
        var resposta = await _http.SendAsync(_app.Requisicao(corpo, id: id));
        Assert.Equal(HttpStatusCode.Accepted, resposta.StatusCode);
    }

    private async Task<int> EsvaziarAsync()
    {
        var processados = 0;
        while (await _app.Processador.ProcessarProximoAsync())
        {
            processados++;
        }

        return processados;
    }

    private async Task<string> StatusDaCobrancaAsync(string id) =>
        (await _http.GetFromJsonAsync<JsonElement>($"/cobrancas/{id}")).GetProperty("status").GetString()!;

    [Fact]
    public async Task Evento_pendente_e_processado_uma_vez()
    {
        var agora = _app.Relogio.GetUtcNow();
        await EnviarAsync(WebhookFactory.Cobranca("cobranca.paga", "cob_100", agora), "evt_1");

        Assert.Equal(1, await EsvaziarAsync());
        Assert.Equal(0, await EsvaziarAsync());
        Assert.Equal("Processado", (await _app.Armazem.ObterAsync(WebhookFactory.Fornecedor, "evt_1"))!.Status);
        Assert.Equal("Paga", await StatusDaCobrancaAsync("cob_100"));
    }

    [Fact]
    public async Task Evento_antigo_que_chega_depois_nao_desfaz_o_mais_novo()
    {
        var agora = _app.Relogio.GetUtcNow();
        await EnviarAsync(WebhookFactory.Cobranca("cobranca.estornada", "cob_200", agora), "evt_novo");
        await EnviarAsync(WebhookFactory.Cobranca("cobranca.paga", "cob_200", agora.AddMinutes(-10)), "evt_antigo");

        await EsvaziarAsync();

        Assert.Equal("Estornada", await StatusDaCobrancaAsync("cob_200"));
    }

    [Fact]
    public async Task Tipo_sem_manipulador_e_concluido_sem_erro()
    {
        await EnviarAsync("""{"tipo":"cliente.atualizado"}""", "evt_ignorado");

        await EsvaziarAsync();

        Assert.Equal("Processado", (await _app.Armazem.ObterAsync(WebhookFactory.Fornecedor, "evt_ignorado"))!.Status);
    }

    [Fact]
    public async Task Falha_reagenda_com_espera_crescente_e_depois_recupera()
    {
        _falha.FalhasRestantes = 2;
        await EnviarAsync("""{"tipo":"teste.falha"}""", "evt_instavel");

        Assert.Equal(1, await EsvaziarAsync());
        Assert.Equal(0, await EsvaziarAsync()); // ainda dentro da espera de 10 s

        _app.Relogio.Advance(ProcessadorDaInbox.Espera(0));
        Assert.Equal(1, await EsvaziarAsync());

        _app.Relogio.Advance(ProcessadorDaInbox.Espera(1) - TimeSpan.FromSeconds(1));
        Assert.Equal(0, await EsvaziarAsync()); // 20 s ainda não passaram

        _app.Relogio.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await EsvaziarAsync());

        var situacao = await _app.Armazem.ObterAsync(WebhookFactory.Fornecedor, "evt_instavel");
        Assert.Equal("Processado", situacao!.Status);
        Assert.Equal(2, situacao.Tentativas);
        Assert.Equal(3, _falha.Chamadas);
    }

    [Fact]
    public async Task Depois_do_maximo_de_tentativas_o_evento_morre()
    {
        _falha.FalhasRestantes = int.MaxValue;
        await EnviarAsync("""{"tipo":"teste.falha"}""", "evt_morto");

        for (var i = 0; i < ProcessadorDaInbox.MaximoDeTentativas + 2; i++)
        {
            await EsvaziarAsync();
            _app.Relogio.Advance(TimeSpan.FromMinutes(10));
        }

        var situacao = await _app.Armazem.ObterAsync(WebhookFactory.Fornecedor, "evt_morto");
        Assert.Equal("Morto", situacao!.Status);
        Assert.Equal(ProcessadorDaInbox.MaximoDeTentativas, situacao.Tentativas);
        Assert.Equal(ProcessadorDaInbox.MaximoDeTentativas, _falha.Chamadas);
        Assert.Contains("falha simulada", situacao.UltimoErro);
    }

    [Fact]
    public async Task Item_preso_por_queda_do_processo_volta_quando_o_prazo_vence()
    {
        await EnviarAsync("""{"tipo":"cliente.atualizado"}""", "evt_preso");

        // Simula um processo que reservou o item e morreu antes de concluir.
        Assert.NotNull(await _app.Armazem.ReservarProximoAsync(ProcessadorDaInbox.Prazo));
        Assert.Equal(0, await EsvaziarAsync());

        _app.Relogio.Advance(ProcessadorDaInbox.Prazo);
        Assert.Equal(1, await EsvaziarAsync());
        Assert.Equal("Processado", (await _app.Armazem.ObterAsync(WebhookFactory.Fornecedor, "evt_preso"))!.Status);
    }

    private sealed class FalhaControlada : IManipuladorDeEvento
    {
        public int FalhasRestantes { get; set; }

        public int Chamadas { get; private set; }

        public bool Atende(string tipo) => tipo == "teste.falha";

        public Task ProcessarAsync(ItemDaInbox evento, CancellationToken ct)
        {
            Chamadas++;
            if (FalhasRestantes-- > 0)
            {
                throw new InvalidOperationException("falha simulada");
            }

            return Task.CompletedTask;
        }
    }
}
