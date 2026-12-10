using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace WebhookInbox.Tests;

public sealed class ReceptorTests : IDisposable
{
    private readonly WebhookFactory _app = new();
    private readonly HttpClient _http;

    public ReceptorTests() => _http = _app.CreateClient();

    public void Dispose()
    {
        _http.Dispose();
        _app.Dispose();
    }

    private string Corpo(string cobranca = "cob_001") => WebhookFactory.Cobranca("cobranca.paga", cobranca, _app.Relogio.GetUtcNow());

    private static async Task<string?> CodigoAsync(HttpResponseMessage resposta) =>
        (await resposta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();

    [Fact]
    public async Task Primeira_entrega_e_aceita_e_vai_para_a_inbox()
    {
        var resposta = await _http.SendAsync(_app.Requisicao(Corpo(), id: "msg_aceita"));

        Assert.Equal(HttpStatusCode.Accepted, resposta.StatusCode);
        var situacao = await _app.Armazem.ObterAsync(WebhookFactory.Fornecedor, "msg_aceita");
        Assert.Equal("Pendente", situacao?.Status);
    }

    [Fact]
    public async Task Reentrega_identica_responde_200_sem_gravar_de_novo()
    {
        var corpo = Corpo();
        await _http.SendAsync(_app.Requisicao(corpo, id: "msg_repetida"));

        var segunda = await _http.SendAsync(_app.Requisicao(corpo, id: "msg_repetida"));

        Assert.Equal(HttpStatusCode.OK, segunda.StatusCode);
        Assert.Equal(1, (await _app.Armazem.ContarPorStatusAsync())["Pendente"]);
    }

    [Fact]
    public async Task Mesmo_id_com_outro_corpo_e_conflito()
    {
        await _http.SendAsync(_app.Requisicao(Corpo("cob_001"), id: "msg_conflito"));

        var segunda = await _http.SendAsync(_app.Requisicao(Corpo("cob_002"), id: "msg_conflito"));

        Assert.Equal(HttpStatusCode.Conflict, segunda.StatusCode);
        Assert.Equal("id_reutilizado", await CodigoAsync(segunda));
    }

    [Fact]
    public async Task Entregas_simultaneas_do_mesmo_evento_gravam_uma_vez()
    {
        var corpo = Corpo();
        var respostas = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => _http.SendAsync(_app.Requisicao(corpo, id: "msg_corrida"))));

        Assert.Equal(1, respostas.Count(r => r.StatusCode == HttpStatusCode.Accepted));
        Assert.Equal(19, respostas.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, (await _app.Armazem.ContarPorStatusAsync())["Pendente"]);
    }

    [Fact]
    public async Task Assinatura_errada_e_recusada_e_nada_e_gravado()
    {
        var resposta = await _http.SendAsync(_app.Requisicao(Corpo(), id: "msg_falsa", segredo: RandomNumberGenerator.GetBytes(32)));

        Assert.Equal(HttpStatusCode.Unauthorized, resposta.StatusCode);
        Assert.Equal("assinatura_invalida", await CodigoAsync(resposta));
        Assert.Null(await _app.Armazem.ObterAsync(WebhookFactory.Fornecedor, "msg_falsa"));
    }

    [Fact]
    public async Task Segredo_anterior_ainda_e_aceito_durante_a_rotacao()
    {
        var resposta = await _http.SendAsync(_app.Requisicao(Corpo(), segredo: _app.SegredoAntigo));

        Assert.Equal(HttpStatusCode.Accepted, resposta.StatusCode);
    }

    [Fact]
    public async Task Replay_de_mensagem_antiga_com_assinatura_valida_e_recusado()
    {
        var capturada = _app.Requisicao(Corpo(), id: "msg_replay", enviadoEm: _app.Relogio.GetUtcNow().AddMinutes(-6));

        var resposta = await _http.SendAsync(capturada);

        Assert.Equal(HttpStatusCode.Unauthorized, resposta.StatusCode);
        Assert.Equal("fora_da_janela", await CodigoAsync(resposta));
    }

    [Fact]
    public async Task Replay_dentro_da_janela_e_barrado_pela_idempotencia()
    {
        var corpo = Corpo();
        await _http.SendAsync(_app.Requisicao(corpo, id: "msg_rapida"));
        _app.Relogio.Advance(TimeSpan.FromMinutes(4));

        var replay = await _http.SendAsync(_app.Requisicao(corpo, id: "msg_rapida", enviadoEm: _app.Relogio.GetUtcNow().AddMinutes(-4)));

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(1, (await _app.Armazem.ContarPorStatusAsync())["Pendente"]);
    }

    [Fact]
    public async Task Sem_cabecalhos_e_400()
    {
        var resposta = await _http.PostAsync($"/webhooks/{WebhookFactory.Fornecedor}", JsonContent.Create(new { tipo = "cobranca.paga" }));

        Assert.Equal(HttpStatusCode.BadRequest, resposta.StatusCode);
        Assert.Equal("cabecalhos_invalidos", await CodigoAsync(resposta));
    }

    [Fact]
    public async Task Id_longo_demais_e_400()
    {
        var resposta = await _http.SendAsync(_app.Requisicao(Corpo(), id: new string('x', 129)));

        Assert.Equal(HttpStatusCode.BadRequest, resposta.StatusCode);
    }

    [Theory]
    [InlineData("não é json")]
    [InlineData("[1,2,3]")]
    [InlineData("""{"dados":{}}""")]
    [InlineData("""{"tipo":42}""")]
    [InlineData("""{"tipo":""}""")]
    public async Task Corpo_assinado_mas_invalido_e_400(string corpo)
    {
        var resposta = await _http.SendAsync(_app.Requisicao(corpo));

        Assert.Equal(HttpStatusCode.BadRequest, resposta.StatusCode);
        Assert.Equal("corpo_invalido", await CodigoAsync(resposta));
    }

    [Fact]
    public async Task Corpo_acima_do_limite_e_413()
    {
        var grande = $$"""{"tipo":"cobranca.paga","lixo":"{{new string('a', 70_000)}}"}""";

        var resposta = await _http.SendAsync(_app.Requisicao(grande));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, resposta.StatusCode);
    }

    [Fact]
    public async Task Fornecedor_desconhecido_e_404()
    {
        var req = _app.Requisicao(Corpo());
        req.RequestUri = new Uri("/webhooks/outro", UriKind.Relative);

        var resposta = await _http.SendAsync(req);

        Assert.Equal(HttpStatusCode.NotFound, resposta.StatusCode);
    }
}
