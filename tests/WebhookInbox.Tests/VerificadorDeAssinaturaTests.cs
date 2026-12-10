using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using WebhookInbox.Assinatura;

namespace WebhookInbox.Tests;

public sealed class VerificadorDeAssinaturaTests
{
    private static readonly DateTimeOffset Agora = new(2026, 3, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Tolerancia = TimeSpan.FromMinutes(5);
    private static readonly byte[] Corpo = Encoding.UTF8.GetBytes("""{"tipo":"cobranca.paga"}""");

    private readonly byte[] _segredo = RandomNumberGenerator.GetBytes(32);
    private readonly VerificadorDeAssinatura _verificador = new(new FakeTimeProvider(Agora));

    private FalhaDeVerificacao Verificar(string assinatura, string id = "msg_1", long? ts = null, byte[]? corpo = null, byte[][]? segredos = null) =>
        _verificador.Verificar(segredos ?? [_segredo], id, (ts ?? Agora.ToUnixTimeSeconds()).ToString(), assinatura, corpo ?? Corpo, Tolerancia);

    private string Assinar(string id = "msg_1", long? ts = null, byte[]? corpo = null, byte[]? segredo = null) =>
        VerificadorDeAssinatura.Assinar(segredo ?? _segredo, id, ts ?? Agora.ToUnixTimeSeconds(), corpo ?? Corpo);

    [Fact]
    public void Assinatura_correta_passa() => Assert.Equal(FalhaDeVerificacao.Nenhuma, Verificar(Assinar()));

    [Fact]
    public void Corpo_alterado_em_um_byte_falha()
    {
        var alterado = (byte[])Corpo.Clone();
        alterado[^2] ^= 1;
        Assert.Equal(FalhaDeVerificacao.AssinaturaInvalida, Verificar(Assinar(), corpo: alterado));
    }

    [Fact]
    public void Trocar_o_id_invalida_a_assinatura() =>
        Assert.Equal(FalhaDeVerificacao.AssinaturaInvalida, Verificar(Assinar(id: "msg_1"), id: "msg_2"));

    [Fact]
    public void Trocar_o_timestamp_invalida_a_assinatura()
    {
        var ts = Agora.ToUnixTimeSeconds();
        Assert.Equal(FalhaDeVerificacao.AssinaturaInvalida, Verificar(Assinar(ts: ts), ts: ts - 1));
    }

    [Fact]
    public void Segredo_errado_falha() =>
        Assert.Equal(FalhaDeVerificacao.AssinaturaInvalida, Verificar(Assinar(segredo: RandomNumberGenerator.GetBytes(32))));

    [Fact]
    public void Rotacao_aceita_o_segredo_anterior()
    {
        var antigo = RandomNumberGenerator.GetBytes(32);
        Assert.Equal(FalhaDeVerificacao.Nenhuma, Verificar(Assinar(segredo: antigo), segredos: [_segredo, antigo]));
    }

    [Fact]
    public void Basta_uma_das_assinaturas_do_cabecalho_conferir()
    {
        var outra = VerificadorDeAssinatura.Assinar(RandomNumberGenerator.GetBytes(32), "msg_1", Agora.ToUnixTimeSeconds(), Corpo);
        Assert.Equal(FalhaDeVerificacao.Nenhuma, Verificar($"{outra} {Assinar()}"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("v1")]
    [InlineData("v1,")]
    [InlineData("v1,não-é-base64")]
    [InlineData("v1,AAAA")]
    [InlineData("v2,AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public void Cabecalho_malformado_falha_sem_excecao(string assinatura) =>
        Assert.Equal(FalhaDeVerificacao.AssinaturaInvalida, Verificar(assinatura));

    [Theory]
    [InlineData(-300, FalhaDeVerificacao.Nenhuma)]
    [InlineData(300, FalhaDeVerificacao.Nenhuma)]
    [InlineData(-301, FalhaDeVerificacao.ForaDaJanela)]
    [InlineData(301, FalhaDeVerificacao.ForaDaJanela)]
    public void Janela_de_tempo_vale_nos_dois_sentidos(int deslocamento, FalhaDeVerificacao esperado)
    {
        var ts = Agora.ToUnixTimeSeconds() + deslocamento;
        Assert.Equal(esperado, Verificar(Assinar(ts: ts), ts: ts));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-10")]
    [InlineData("1.5")]
    [InlineData("99999999999999999999")]
    public void Timestamp_que_nao_e_inteiro_positivo_falha(string ts) =>
        Assert.Equal(FalhaDeVerificacao.TimestampInvalido,
            _verificador.Verificar([_segredo], "msg_1", ts, Assinar(), Corpo, Tolerancia));
}
