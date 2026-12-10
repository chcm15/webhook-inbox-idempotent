# webhook-inbox-idempotent

Receptor de webhooks em .NET 10 com assinatura HMAC, janela de tempo contra replay, idempotência e inbox com reprocessamento.

Projeto de estudo pessoal, com dados sintéticos.

## Problema

Receber webhook parece simples: um POST e pronto. Na prática aparecem quatro problemas. Qualquer um pode chamar a URL. Uma mensagem capturada pode ser enviada de novo. O remetente reenvia o mesmo evento várias vezes. E se o processamento demora ou falha dentro da requisição, o remetente desiste e reenvia, ou o evento se perde.

Este projeto separa receber de processar. O receptor só confere quem mandou, se está no prazo e se já viu aquele evento, grava numa inbox e responde 202. Um laço de fundo processa com reprocessamento e prazo.

## Arquitetura

```mermaid
flowchart LR
    rem["Remetente fictício"] -->|"POST /webhooks/{fornecedor}<br/>webhook-id, webhook-timestamp, webhook-signature"| rec["Receptor"]
    rec --> t{"Tamanho, cabeçalhos,<br/>janela de 5 min e HMAC"}
    t -->|"falhou"| r4["400, 401 ou 413"]
    t -->|"ok"| ins{"INSERT na inbox<br/>chave única (fornecedor, id)"}
    ins -->|"novo"| a202["202"]
    ins -->|"mesmo corpo"| a200["200 duplicado"]
    ins -->|"corpo diferente"| a409["409"]
    a202 -.-> db[("SQLite<br/>inbox e cobrancas")]
    w["Trabalhador da inbox<br/>reserva com prazo"] -->|"pendentes"| db
    w --> m["Manipulador de cobrança<br/>só aplica evento mais novo"]
    m -->|"falha"| re["Reagenda 10, 20, 40, 80 s<br/>depois Morto"]
```

Pastas de `src/WebhookInbox`:

| Pasta | Papel |
|---|---|
| `Assinatura` | Verificação HMAC, janela de tempo, rotação de segredos e validação da configuração |
| `Api` | Endpoint de recepção: lê o corpo cru com limite e responde 202, 200, 409 ou erro |
| `Inbox` | Armazenamento em SQLite: registro idempotente, reserva com prazo, reagendamento |
| `Processamento` | Processador, laço de fundo e o manipulador de cobranças fictícias |

## Como rodar

Só precisa do SDK do .NET 10. Gere um segredo e suba a API:

```bash
export Webhooks__Fornecedores__cobrancas__Segredos__0=$(openssl rand -base64 32)
dotnet run --project src/WebhookInbox
```

Sem segredo a API não sobe, de propósito. Para mandar um webhook assinado, no mesmo terminal:

```bash
id="msg_$(date +%s)"; ts=$(date +%s)
body='{"tipo":"cobranca.paga","ocorridoEm":"2026-03-02T12:00:00Z","dados":{"cobrancaId":"cob_001","valorCentavos":12990}}'
secret=$(echo "$Webhooks__Fornecedores__cobrancas__Segredos__0" | base64 -d | xxd -p -c 256)
sig=$(printf '%s.%s.%s' "$id" "$ts" "$body" | openssl dgst -sha256 -mac HMAC -macopt hexkey:$secret -binary | base64)
curl -i localhost:5090/webhooks/cobrancas -H "webhook-id: $id" -H "webhook-timestamp: $ts" -H "webhook-signature: v1,$sig" -d "$body"
curl localhost:5090/inbox/cobrancas/$id
curl localhost:5090/cobrancas/cob_001
```

Repita o mesmo `curl` e a resposta passa de 202 para 200. Mude o corpo mantendo o id e recebe 409.

## Decisões

- [ADR 0001: assinatura sobre id, timestamp e corpo](docs/adr/0001-assinatura-com-id-e-timestamp.md). Porque assinar só o corpo deixaria trocar o timestamp e driblar a janela contra replay.
- [ADR 0002: inbox com chave única](docs/adr/0002-inbox-com-chave-unica.md). Porque responder rápido e deduplicar no banco resolve reentrega e lentidão de uma vez.
- [ADR 0003: SQLite local](docs/adr/0003-sqlite-local.md). Porque o estudo roda e testa sem Docker nem rede.
- Corpo lido como bytes crus, com limite de 64 KB. Porque a assinatura vale para os bytes exatos e um corpo enorme não pode consumir memória antes da verificação.
- Corpo recusado nunca vai para o log. Porque não é confiável e pode carregar dado pessoal.
- Tipo de evento desconhecido é concluído e ignorado. Porque devolver erro faria o remetente reenviar para sempre algo que nunca será tratado.

## Testes

```bash
dotnet test
```

| Arquivo | O que cobre |
|---|---|
| `VerificadorDeAssinaturaTests` | Corpo, id e timestamp adulterados, segredo errado, rotação, várias assinaturas, cabeçalho malformado, bordas exatas da janela |
| `ReceptorTests` | HTTP de ponta a ponta: 202, 200 na reentrega, 409, 20 entregas simultâneas viram uma linha, replay fora e dentro da janela, 400, 401, 404, 413 |
| `ProcessadorTests` | Processamento único, evento fora de ordem, tipo desconhecido, espera exponencial com relógio simulado, item morto, prazo vencido depois de queda |
| `ConfiguracaoTests` | A API não sobe sem segredo ou com segredo curto |

Os testes usam xUnit v3 no Microsoft Testing Platform, `WebApplicationFactory`, `FakeTimeProvider` e SQLite em arquivo temporário. Nenhum teste usa rede. O CI compila, roda os testes e faz varredura de segredos com gitleaks.

## Limitações e próximos passos

- Um processo só. Para escalar, trocar SQLite por PostgreSQL com `SKIP LOCKED`.
- Inbox sem limpeza por idade.
- Rotas de consulta (`/inbox`, `/cobrancas`) sem autenticação: servem só para o estudo.
- Sem limite de taxa por remetente.
- Itens mortos só se reprocessam editando o banco. Falta um endpoint administrativo de reenvio.

## Licença

[MIT](LICENSE).
