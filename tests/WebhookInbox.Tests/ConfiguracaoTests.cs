using WebhookInbox.Assinatura;

namespace WebhookInbox.Tests;

public sealed class ConfiguracaoTests
{
    [Fact]
    public void Fornecedor_sem_segredo_impede_a_subida()
    {
        var opcoes = new OpcoesDeWebhook { Fornecedores = { ["cobrancas"] = new OpcoesDeFornecedor() } };

        Assert.Contains(opcoes.Validar(), p => p.Contains("sem segredo"));
    }

    [Theory]
    [InlineData("curto")]
    [InlineData("AAAAAAAAAAAAAAAA")]
    public void Segredo_curto_ou_invalido_impede_a_subida(string segredo)
    {
        var opcoes = new OpcoesDeWebhook { Fornecedores = { ["cobrancas"] = new OpcoesDeFornecedor { Segredos = [segredo] } } };

        Assert.NotEmpty(opcoes.Validar());
    }

    [Fact]
    public void Segredo_de_32_bytes_e_aceito()
    {
        var opcoes = new OpcoesDeWebhook
        {
            Fornecedores = { ["cobrancas"] = new OpcoesDeFornecedor { Segredos = [Convert.ToBase64String(new byte[32])] } },
        };

        Assert.Empty(opcoes.Validar());
    }
}
