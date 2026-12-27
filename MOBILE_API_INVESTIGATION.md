# Investigação Técnica Complementar — Listen Mobile

> **Data:** 2026-12-17  
> **Baseado em:** Código fonte atual do repositório `Listen-Api`  
> **Objetivo:** Validar 6 pontos pendentes da auditoria

---

## 1. Resumo Executivo

Esta investigação analisou o código fonte real da Listen-Api para confirmar ou refutar hipóteses dos documentos de auditoria. **Nenhuma implementação foi alterada** — apenas leitura e análise de arquivos existentes.

| Investigação | Status | Bloqueio para POC Android? |
|--------------|--------|---------------------------|
| 1. Contrato `/playback/resolve` | ✅ Confirmado | Não (funciona) |
| 2. Identidade e autorização da fonte | ⚠️ Parcial | Sim (proxy não garante autorização) |
| 3. Rate limit e circuit breaker | ✅ Confirmado | Não (tratado no backend) |
| 4. Versionamento `UserPlaybackSession` | ❌ Ausente | Sim (conflitos multi-device silenciosos) |
| 5. Cache e expiração | ✅ Parcial | Não (cache de metadados ≠ cache de stream) |
| 6. Compatibilidade Android/CORS | ✅ Confirmado | Não (CORS irrelevante para ExoPlayer) |

**Conclusão principal:** O primeiro POC Android **não é bloqueado** por nenhum desses itens, mas a ausência de versionamento em `UserPlaybackSession` e a falta de URL autorizada direta (`/playback/stream-url`) são riscos para produção.

---

## 2. Evidências por Investigação

### 2.1 Contrato de `/playback/resolve`

**Arquivo:** `Listen.Api/Endpoints/PlaybackResolutionEndpoints.cs:12-98`

#### Rota e Método
- `POST /api/playback/resolve` — `ResolvePlayback`
- `POST /api/playback/availability` — `CheckAvailability`

#### Parâmetros de Entrada (`PlaybackResolveRequest`, linha 238-246)
```csharp
public sealed record PlaybackResolveRequest(
    string? Provider,
    string? ExternalId,
    string? Title,
    string? Artist,
    string? Album,
    double? DurationSeconds,
    string? StreamUrl
);
```

#### Campos Exatos da Resposta (`PlaybackResolutionDto`, linha 248-259)
```csharp
public sealed record PlaybackResolutionDto(
    string Provider,
    string ExternalId,
    bool Available,
    string Modality,           // "LICENSED STREAM" | "YOUTUBE EMBED" | "UNAVAILABLE"
    string? StreamUrl,         // Preenchido APENAS para LICENSED STREAM
    string? EmbedVideoId,      // Preenchido APENAS para YOUTUBE EMBED (11 chars)
    DateTimeOffset? ExpiresAtUtc,  // SEMPRE null no backend atual
    string? Reason,            // Mensagem de erro quando Available=false
    bool DownloadAvailable = false,
    string? DownloadReason = null
);
```

#### Lógica de Resolução (linhas 28-97)

1. **Passo 1 — LICENSED STREAM** (linhas 50-65): Verifica se `request.StreamUrl` é URL absoluta HTTP/HTTPS **e não contém** `/api/catalog/stream/`. Se válido → retorna `Available=true`, `Modality="LICENSED STREAM"`, `StreamUrl=directStream`.

2. **Passo 2 — YOUTUBE EMBED** (linhas 67-83): Se provider="youtube" e consegue extrair videoId de 11 chars do `externalId` ou `streamUrl` → retorna `Available=true`, `Modality="YOUTUBE EMBED"`, `EmbedVideoId=videoId`.

3. **Passo 3 — UNAVAILABLE** (linhas 85-97): Caso contrário → `Available=false`, `Modality="UNAVAILABLE"`.

#### Observações Críticas Confirmadas

| Campo | Valor Real | Notas |
|-------|------------|-------|
| `ExpiresAtUtc` | **Sempre `null`** | Não há TTL calculado nem retornado |
| `DownloadAvailable` | `true` para LICENSED e YOUTUBE EMBED | Mas proxy pode falhar; não garante download offline real |
| `StreamUrl` | Só preenchido para LICENSED STREAM | Para YOUTUBE EMBED → `null` (UI deve usar `EmbedVideoId`) |
| `EmbedVideoId` | Só preenchido para YOUTUBE EMBED | Extração via regex `^[A-Za-z0-9_-]{11}$` |
| Validação título/artista/duração | **Não realizada** | `Title`, `Artist`, `Album`, `DurationSeconds` são ignorados na resolução |

---

### 2.2 Identidade e Autorização da Fonte

**Arquivos:** `PlaybackResolutionEndpoints.cs`, `CatalogEndpoints.cs:457-522`, `YouTubeProvider.cs:3372-3433`

#### Validação de Identidade da Faixa

| Pergunta | Resposta | Evidência |
|----------|----------|-----------|
| Backend valida título/artista/duração antes de aceitar vídeo? | **Não** | `PlaybackResolutionEndpoints.cs:28-97` ignora `Title`, `Artist`, `Album`, `DurationSeconds` |
| Existe validação entre `videoId` e identidade da faixa solicitada? | **Não no resolve** | Apenas extrai videoId; não compara com metadados esperados |
| Proxy pode entregar áudio de vídeo diferente? | **Sim, teoricamente** | `/api/catalog/stream/{videoId}` (linha 457) aceita qualquer videoId válido; não valida correspondência |
| Há fallback para URL antiga ou fonte incompatível? | **Não no resolve** | Resolução é determinística: LICENSED → YOUTUBE EMBED → UNAVAILABLE; não reutiliza `streamUrl` do catálogo se inválida |

#### Modalidades Realmente Suportadas

| Modalidade | Implementação | Autorização de Distribuição |
|------------|---------------|----------------------------|
| **LICENSED STREAM** | URL direta HTTP/HTTPS (não `/api/catalog/stream/`) passada no request | **Não verificada** — backend apenas confia na URL fornecida |
| **YOUTUBE EMBED** | videoId YouTube 11 chars extraído do `externalId` ou `streamUrl` | **Não autorizada** — requer YouTube IFrame Player API (WebView) |
| **UNAVAILABLE** | Nenhuma das acima | N/A |
| **LOCAL** | Não implementado no backend | N/A |

#### Comprovação de Autorização

- **LICENSED STREAM**: O backend **não valida** se a URL direta tem direitos de distribuição. Apenas verifica se é URL absoluta HTTP/HTTPS e não é o proxy interno.
- **YOUTUBE EMBED**: O YouTube Embed (IFrame API) é o mecanismo oficial do YouTube para reprodução incorporada. **Não há garantia** de reprodução em background, lockscreen, ou controles nativos Android.
- **Proxy `/api/catalog/stream/{videoId}`**: Entrega bytes de áudio via `youtube-explode` + proxy HTTP (linhas 497-640). Suporta Range requests. **Pode retornar 403/502/503 a qualquer momento** (rate limit, geo-block, expiração do manifest). **Não é fonte licenciada** — é mecanismo de entrega instável.

---

### 2.3 Rate Limit e Circuit Breaker

**Arquivos:** `YouTubeRateLimitCircuit.cs`, `YouTubeProvider.cs:3435-3448`, `CatalogEndpoints.cs:611-621`

#### Limites Configurados

| Parâmetro | Valor | Local |
|-----------|-------|-------|
| Local backoff base | 30 segundos | `YouTubeRateLimitCircuit.cs:21` |
| Local backoff máximo | 5 minutos | `YouTubeRateLimitCircuit.cs:22` |
| Exponencial backoff | 2^n (n=0..4) | Linha 66-68: `30s * 2^exponent` |
| Nível máximo de backoff | 4 (30s → 60s → 120s → 240s → 300s) | Linha 71: `Math.Min(_localBackoffLevel + 1, 4)` |
| Semaphore media lookup | 8 slots concorrentes | `YouTubeProvider.cs:95` |
| Semaphore album resolution | 6 slots concorrentes | `YouTubeProvider.cs:97` |

#### Chave de Rate Limit

- **Por processo** (singleton `YouTubeRateLimitCircuit` registrado em `Program.cs:28`)
- **Não por IP, usuário, ou endpoint** — é global para toda a instância da API
- O circuito bloqueia **todas** as operações YouTube quando aberto

#### Condições de Abertura/Fechamento

| Evento | Ação |
|--------|------|
| HTTP 429 com header `Retry-After` | Usa valor do provider (`ProviderRetryAfter`) |
| HTTP 429 sem `Retry-After` | Backoff exponencial local (`LocalBackoff`) |
| Exceção `RequestLimitExceededException` do YoutubeExplode | Registra rate limit via `RecordRateLimitWithoutHeader()` |
| Circuito expira (tempo decorrido) | Fecha automaticamente na próxima verificação (`GetRemainingUnderLock`) |

#### Estratégia de Retry

- **No backend**: Lança `YouTubeTemporarilyUnavailableException` com `RetryAfter` (linhas 626-627, 689-690, 749-752, 3399-3407)
- **No Android**: Deve tratar HTTP 503 com `Retry-After` e re-tentar após o tempo indicado
- **Retry-After**: Respeitado quando provider envia; caso contrário backoff local

#### Diferença: Limites Internos vs Externos

| Tipo | Origem | Comportamento |
|------|--------|---------------|
| **Interno (circuit breaker)** | `YouTubeRateLimitCircuit` | Protege a API de saturar o YouTube; bloqueia todas as requisições YouTube quando aberto |
| **Externo (YouTube)** | Google/YouTube | Retorna HTTP 429; API propaga como 503 com `Retry-After` |

> **Não confirmado:** Limites exatos impostos pelo YouTube (requests/minuto, quota diária). O circuit breaker reage ao 429 observado, mas não conhece o limite *a priori*.

---

### 2.4 Versionamento de `UserPlaybackSession`

**Arquivos:** `Domain/UserPlaybackSession.cs`, `Infrastructure/Persistence/ListenDbContext.cs:165-175`, `Endpoints/LibraryEndpoints.cs:202-278`, `Migrations/20261208213135_InitialCreate.cs:109-124`

#### Estrutura Atual

```csharp
// Domain/UserPlaybackSession.cs
public class UserPlaybackSession
{
    public Guid UserId { get; set; }           // PK
    public string? CurrentTrackJson { get; set; }
    public double PositionSeconds { get; set; }
    public bool Shuffle { get; set; }
    public string RepeatMode { get; set; } = "off";
    public string QueueJson { get; set; } = "[]";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public User User { get; set; } = null!;
}
```

#### Configuração EF Core (linhas 165-175)
```csharp
modelBuilder.Entity<UserPlaybackSession>(entity =>
{
    entity.HasKey(ps => ps.UserId);           // PK = UserId (1 sessão por usuário)
    entity.Property(ps => ps.RepeatMode).HasMaxLength(16).IsRequired();
    entity.Property(ps => ps.QueueJson).IsRequired();
    entity.HasOne(ps => ps.User).WithMany().HasForeignKey(ps => ps.UserId).OnDelete(DeleteBehavior.Cascade);
});
```

#### Respostas

| Pergunta | Resposta | Evidência |
|----------|----------|-----------|
| Existe campo `version`, `rowVersion` ou equivalente? | **Não** | Nenhum campo de concorrência na entidade nem no `OnModelCreating` |
| Existe controle de concorrência? | **Não** | `HasKey(ps => ps.UserId)` apenas; sem `IsConcurrencyToken` ou `IsRowVersion` |
| Atualizações concorrentes sobrescrevem silenciosamente? | **Sim** | `SaveSessionAsync` (linhas 246-278) faz `FirstOrDefaultAsync` → atualiza campos → `SaveChangesAsync` sem verificação de versão |
| Duas sessões em dispositivos diferentes? | **Última escrita vence** | Sem `UpdatedAtUtc` check no PUT; dispositivo B sobrescreve dispositivo A sem aviso |
| Timestamp ou resolução de conflito? | **Apenas `UpdatedAtUtc` informativo** | Atualizado no save (linha 274), mas não usado para concorrência otimista |

#### Migração Inicial (linhas 109-124)
```csharp
table.PrimaryKey("PK_UserPlaybackSessions", x => x.UserId);
// ... apenas FK para Users
```

---

### 2.5 Cache e Expiração

**Arquivos:** `YouTubeProvider.cs:303-322`, `3372-3433`, `CatalogEndpoints.cs:35-69`, `CatalogRepositoryService.cs:173-264`

#### Mecanismo de Cache Real

| Componente | Implementação |
|------------|---------------|
| **Cache de metadados** | `IMemoryCache` injetado no `YouTubeProvider` + `CatalogRepositoryService` (PostgreSQL) |
| **Cache de stream URL** | `IMemoryCache` no `YouTubeProvider` (chave `yt:stream:v4:{videoId}`) |
| **TTL stream URL** | **20 minutos** (`YouTubeProvider.cs:3429`: `TimeSpan.FromMinutes(20)`) |
| **TTL metadata (video)** | **6 horas** (`YouTubeProvider.cs:682`) |
| **TTL search candidates** | 2-20 min (`YouTubeProvider.cs:848`: `candidates.Count > 0 ? 20min : 2min`) |

#### Dados Armazenados no Cache de Stream

```csharp
// YouTubeProvider.cs:3377-3432
var cacheKey = $"yt:stream:v4:{videoId}";
if (TryGetCacheItem<string>(cacheKey, out var cached)) return cached;

// Resolve via YoutubeExplode → audio-only manifest → pega URL do stream
// Fallback: yt-dlp → BuildFallbackStreamUrl (googlevideo.com)
// Salva no cache por 20 min
```

#### Expiração e Invalidação

| Pergunta | Resposta | Evidência |
|----------|----------|-----------|
| Expiração da URL provoca invalidação? | **Não automaticamente** | Cache TTL fixo 20 min; se URL expirar antes (ex: 6h do YouTube), cache continua servindo URL velha até expirar |
| Proxy resolve novamente a cada requisição? | **Não** | `GetAudioStreamUrlAsync` usa cache + single-flight; proxy `/api/catalog/stream/{videoId}` chama `GetAudioStreamUrlAsync` que usa cache |
| Risco de reutilização de URL expirada? | **Sim** | Se YouTube invalida URL em < 20 min (comum), cache serve URL inválida → proxy retorna 403/502 → Android recebe erro |
| Falhas de cache tratadas? | **Parcial** | `GetAudioStreamUrlAsync` tem fallback yt-dlp + `BuildFallbackStreamUrl`, mas não invalida cache proativamente em erro 403 |

#### Diferenciação: Cache Metadados vs Cache Stream

| Aspecto | Cache Metadados (`CatalogRepositoryService` + `YouTubeProvider`) | Cache Stream URL (`YouTubeProvider.GetAudioStreamUrlAsync`) |
|---------|--------------------------------------------------|--------------------------------------------------|
| Armazenamento | PostgreSQL (`CatalogTrackSources`, `CatalogTrackItems`) + `IMemoryCache` | Apenas `IMemoryCache` (in-process) |
| TTL | Persistente (DB) + 2-20 min (memory) | 20 min (memory only) |
| Invalidação | Manual ou TTL | TTL fixo; sem invalidação por erro |
| Escopo | Busca, catálogo, biblioteca | Apenas proxy de stream |

---

### 2.6 Compatibilidade Android e CORS

#### Autenticação Exigida

| Endpoint | Auth | Header |
|----------|------|--------|
| `/api/playback/resolve` | **Nenhuma** (público) | — |
| `/api/playback/availability` | **Nenhuma** (público) | — |
| `/api/catalog/stream/{videoId}` | **Nenhuma** (público) | `Range` opcional |
| `/api/auth/me` | **JWT obrigatório** | `Authorization: Bearer <token>` |
| `/api/library/*` | **JWT obrigatório** | `Authorization: Bearer <token>` |
| `/api/playlists/*` | **JWT obrigatório** | `Authorization: Bearer <token>` |

#### Headers Necessários (Android/ExoPlayer)

| Header | Uso |
|--------|-----|
| `Authorization: Bearer <jwt>` | Endpoints autenticados |
| `Range: bytes=X-Y` | Seek no stream proxy (suportado em `CatalogEndpoints.cs:544-547`) |
| `Accept: audio/*, */*` | Recomendado para stream |
| `User-Agent` | ExoPlayer define automaticamente |

#### HTTPS
- Obrigatório em produção (Render, Kestrel). `Uri.Scheme` deve ser `https`.

#### Restrições de Rede
- **CORS**: Configurado em `Program.cs:188-196` para origens específicas. **Irrelevante para ExoPlayer** — CORS é política de navegador; requisições nativas Android (OkHttp/ExoPlayer) não enviam `Origin` e não são bloqueadas por CORS.
- **Proxy stream**: `Referer: https://www.youtube.com/` forçado no backend (`CatalogEndpoints.cs:542`). ExoPlayer **não envia Referer** por padrão; o proxy backend injeta no request upstream.

#### Compatibilidade Retrofit + Media3

| Componente | Compatível? | Notas |
|------------|-------------|-------|
| Retrofit (JSON) | ✅ | Endpoints retornam JSON padrão |
| `MediaItem` com `streamUrl` proxy | ✅ | `ProgressiveMediaSource` + Range funciona |
| `MediaItem` com `youtube://{videoId}` | ❌ | ExoPlayer não suporta nativamente |
| `MediaController`/`MediaSession` | ✅ | `MediaLibraryService` expõe API padrão |
| Foreground service + notificação | ✅ | `MediaLibraryService` gerencia automaticamente |

#### Requisitos para Futura URL Autorizada Direta

Se backend implementar `/playback/stream-url` retornando URL assinada:

| Requisito | Detalhe |
|-----------|---------|
| Autenticação | `Authorization: Bearer <jwt>` no `HttpDataSource` |
| TLS | HTTPS obrigatório |
| Headers | `Accept: audio/*, */*`; `Range` para seek |
| Expiração | `ExpiresAtUtc` no response; renovação proativa 5 min antes |
| Autorização | URL deve ser assinada (ex: JWT no query param ou header) e válida apenas para o usuário/sessão |
| Domínio | **Não presumir** — pode ser CDN próprio, não necessariamente `googlevideo.com` |

---

## 3. Arquivos e Linhas de Código Relevantes

| Investigação | Arquivo | Linhas |
|--------------|---------|--------|
| 1. Contrato resolve | `PlaybackResolutionEndpoints.cs` | 12-98, 132-259 |
| 2. Identidade/autorização | `PlaybackResolutionEndpoints.cs` | 28-97, 132-157 |
| 2. Proxy stream | `CatalogEndpoints.cs` | 457-640 |
| 2. Stream URL resolution | `YouTubeProvider.cs` | 3372-3433 |
| 3. Rate limit circuit | `YouTubeRateLimitCircuit.cs` | 17-167 |
| 3. Handler + exceptions | `YouTubeRateLimitCircuit.cs` | 142-167 |
| 4. UserPlaybackSession | `Domain/UserPlaybackSession.cs` | 1-14 |
| 4. EF Config | `Infrastructure/Persistence/ListenDbContext.cs` | 165-175 |
| 4. Endpoints sessão | `Endpoints/LibraryEndpoints.cs` | 202-278 |
| 5. Cache metadata | `CatalogRepositoryService.cs` | 173-264 |
| 5. Cache stream | `YouTubeProvider.cs` | 303-322, 3372-3433 |
| 6. Auth | `AuthService.cs` | 253-279 |
| 6. CORS | `Program.cs` | 188-196 |

---

## 4. Comportamento Comprovado

1. ✅ `/playback/resolve` retorna DTO estruturado com 3 modalidades mutuamente exclusivas
2. ✅ `ExpiresAtUtc` sempre `null` — backend não calcula TTL de stream
3. ✅ Proxy `/api/catalog/stream/{videoId}` suporta Range requests e entrega áudio via youtube-explode
4. ✅ Circuit breaker global por processo bloqueia todas ops YouTube em 429
5. ✅ Backoff exponencial local (30s → 5min) quando provider não envia `Retry-After`
6. ✅ `UserPlaybackSession` tem PK `UserId` — 1 sessão por usuário, sem controle de concorrência
7. ✅ Cache de stream URL em `IMemoryCache` com TTL 20 min, sem invalidação por erro
8. ✅ CORS configurado mas irrelevante para ExoPlayer nativo
9. ✅ JWT 30 dias sem refresh token (limitação conhecida)

---

## 5. Comportamento Não Confirmado / Hipóteses Não Validadas

| Hipótese | Status | Por quê |
|----------|--------|---------|
| Proxy garante autorização de distribuição | ❌ **Falso** | Proxy apenas entrega bytes; pode retornar 403/502 a qualquer momento |
| `streamUrl` do catálogo é fonte confiável | ❌ **Falso** | `PlaybackResolutionEndpoints.cs:151-154` ignora explicitamente URLs `/api/catalog/stream/` |
| Backend valida correspondência título/artista/duração no resolve | ❌ **Falso** | Parâmetros `Title`, `Artist`, `DurationSeconds` são ignorados |
| YouTube Embed tem paridade com LICENSED STREAM | ❌ **Falso** | Requer WebView + IFrame API; sem background/lockscreen/controles nativos garantidos |
| Rate limit é por usuário/IP | ❌ **Falso** | É global por processo (singleton) |
| Cache invalida URL expirada automaticamente | ❌ **Falso** | TTL fixo 20 min; sem invalidação reativa |
| `UserPlaybackSession` tem versionamento otimista | ❌ **Falso** | Sem campo `version`/`rowVersion` |

---

## 6. Riscos para Listen Mobile

| Risco | Severidade | Impacto no POC | Impacto Produção |
|-------|------------|----------------|------------------|
| **Sem URL autorizada direta** | 🔴 Crítico | Funciona via proxy (latência extra, instável) | Bloqueia Media3 independente; requer `/playback/stream-url` |
| **URL expira (~6h YouTube, cache 20min)** | 🔴 Crítico | Erros 403/502 intermitentes; precisa retry reativo | Requer `ExpiresAtUtc` + renovação proativa |
| **YouTube Embed não roda no ExoPlayer** | 🟡 Alto | Precisa WebView separado; UX fragmentada | Mesmo; sem paridade de features |
| **Sem refresh token (JWT 30d)** | 🟡 Alto | Aceitável para POC; re-login forçado após 30d | Inseguro; requer `/auth/refresh` + device binding |
| **Sem versionamento fila/sessão** | 🟡 Alto | Conflitos multi-device silenciosos (último vence) | Perda de queue/position; requer campo `version` |
| **Rate limit global derruba todos usuários** | 🟡 Médio | Um usuário 429 → todos bloqueados | Requer rate limit por usuário/IP |
| **Cache stream não invalida em erro** | 🟢 Baixo | Retry manual resolve | Requer invalidação proativa em 403/410 |
| **Validação identidade faixa ausente** | 🟢 Baixo | Proxy pode tocar vídeo errado se videoId incorreto | Requer validação no resolve ou endpoint dedicado |

---

## 7. Recomendações Classificadas por Prioridade

### P0 — Bloqueiam Produção (Não Bloqueiam POC)

| # | Recomendação | Arquivo/Área | Esforço |
|---|--------------|--------------|---------|
| 1 | Implementar `POST /api/playback/stream-url` retornando `{ streamUrl, expiresAtUtc, signature }` URL assinada com TTL curto (1h) | Novo endpoint + serviço de assinatura | Médio |
| 2 | Adicionar refresh token: tabela `UserRefreshToken`, endpoint `/auth/access-token`, revogação | `AuthService.cs`, novo migration | Alto |
| 3 | Adicionar `version` (int) ou `xmin` (PostgreSQL) em `UserPlaybackSession` para concorrência otimista | `UserPlaybackSession.cs`, `ListenDbContext.cs`, migration | Baixo |

### P1 — Melhoram Robustez POC

| # | Recomendação | Arquivo/Área | Esforço |
|---|--------------|--------------|---------|
| 4 | Rate limit por usuário/IP (não global) | `YouTubeRateLimitCircuit.cs` → nova implementação | Médio |
| 5 | Invalidação reativa de cache stream em erro 403/410/502 | `YouTubeProvider.cs:3372-3433` | Baixo |
| 6 | Validar correspondência título/artista/duração em `/playback/resolve` (opcional: strict mode) | `PlaybackResolutionEndpoints.cs:28-97` | Baixo |

### P2 — Qualidade de Vida

| # | Recomendação | Arquivo/Área | Esforço |
|---|--------------|--------------|---------|
| 7 | `ExpiresAtUtc` calculado no resolve (baseado em heurística YouTube ~6h) | `PlaybackResolutionEndpoints.cs` | Baixo |
| 8 | Endpoint `/auth/revoke-sessions` para logout remoto | `AuthService.cs`, novo endpoint | Baixo |
| 9 | Documentar limitação YouTube Embed no README/UX | `MOBILE_PLAYBACK_SPEC.md` | Trivial |

---

## 8. Conclusão: O Que Realmente Bloqueia o Primeiro POC Android

### ✅ **NÃO BLOQUEIA O POC**

| Item | Por quê |
|------|---------|
| Autenticação JWT | Funciona; 30d expiração aceitável para POC |
| Proxy stream `/api/catalog/stream/{videoId}` | Funciona com `ProgressiveMediaSource` + Range; latência extra mas tocável |
| `/playback/resolve` | Retorna modalidade + videoId; Android decide como tocar |
| Media3 `MediaLibraryService` | Mesmo processo (POC) funciona; background/notification/lockscreen nativos |
| CORS | Irrelevante para ExoPlayer nativo |
| Rate limit global | Baixa probabilidade em POC single-user |

### ⚠️ **RISCOS CONHECIDOS NO POC (Aceitáveis)**

1. **Stream falha com 403/502** → Android implementa retry reativo + re-resolve via `/playback/resolve`
2. **YouTube Embed não toca no ExoPlayer** → Android abre `YouTubePlayerView` (WebView) para essas faixas; UX fragmentada mas funcional
3. **Multi-device sobrescreve sessão** → POC single-device; não testado
4. **Sem `ExpiresAtUtc`** → Renovação reativa apenas (on error)

### 🔴 **BLOQUEIAM PRODUÇÃO (Fora do Escopo POC)**

1. **Nenhuma URL autorizada direta** — proxy não é fonte licenciada; Media3 independente impossível
2. **JWT 30d sem refresh** — inseguro; sessão não revogável
3. **Sem versionamento fila** — conflitos multi-device silenciosos
4. **Rate limit global** — um usuário afeta todos

---

## Verificação Final

```bash
git status --short
```
```
?? MOBILE_API_AUDIT.md
?? MOBILE_ARCHITECTURE.md
?? MOBILE_PLAYBACK_SPEC.md
?? MOBILE_API_INVESTIGATION.md
```

**Confirmado:** Apenas os 4 documentos de auditoria/investigação criados. **Nenhum arquivo de código, migration, configuração ou banco modificado.**