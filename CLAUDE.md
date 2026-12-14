# CLAUDE.md — Listen-Api

Instruções para agentes que modificam este repositório. Leia também o `../CLAUDE.md` (regras de Git, credenciais e validação de integrações reais valem aqui). **Leia este arquivo antes de modificar qualquer código.**

## Stack

- C# / .NET 11, ASP.NET Core **Minimal APIs**, EF Core 11 + Npgsql (PostgreSQL), xUnit para testes.
- Pacotes principais: `YoutubeExplode` (resolução/busca YouTube), `BCrypt.Net-Next` (hash de senha), `Google.Apis.Auth` (validação de token Google), `Microsoft.AspNetCore.Authentication.JwtBearer`.
- Solução: `Listen.slnx` com dois projetos — `Listen.Api/` e `Listen.Api.Tests/` (`InternalsVisibleTo` habilitado para os testes).

## Estrutura da solução

```
Listen.Api/
  Program.cs                    # Composição: JWT validado no startup, EF Core, CORS, Rate Limiting,
                                # HttpClients nomeados (Deezer, MediaLookup, YoutubeExplode,
                                # ListenBrainz, MusicBrainz), migration automática, mapeamento de endpoints
  Endpoints/                    # Minimal API endpoints (ver seção Endpoints)
  Services/                     # AuthService, CatalogRepositoryService, RecommendationService,
                                # TrackRankingService, IYouTubeProvider
  Domain/                       # Entidades persistidas: User, TrackReference, Playlist, PlaylistTrack,
                                # PlaybackHistoryItem, UserTrackSignal, UserSearchLog, UserPlaybackSession,
                                # CatalogEntities (CatalogArtist, CatalogAlbum, CatalogTrackItem,
                                # CatalogTrackSource)
  Contracts/                    # DTOs de requisição/resposta (Auth, Catalog, Playlist, Recommendation)
  Infrastructure/
    Persistence/ListenDbContext.cs
    Security/JwtConfiguration.cs   # Validação centralizada de Auth:JwtSecret (mín. 32 chars, sem fallback)
    Providers/YouTubeProvider.cs   # Busca/resolução YouTube (YoutubeExplode), gates de concorrência,
                                   # conversão MP3 (yt-dlp/ffmpeg), BuildCanonicalTrackKey
    ListenBrainz/                  # ListenBrainzClient, ListenBrainzTrackRadioDiscovery,
                                   # TrackRadioDiscoveryPipeline, TrackRadioBatchSelector,
                                   # MusicBrainzSeedArtistResolver, ListenBrainzRequestGate,
                                   # MusicBrainzRequestGate
    Performance/                   # ApiPerformanceMiddleware, DatabaseCommandMetricsInterceptor,
                                   # ExternalHttpMetricsHandler, PerformanceCorrelation
  Migrations/                   # Histórico EF Core (aplicado automaticamente no startup)
  docker-compose.yml, Dockerfile
Listen.Api.Tests/               # xUnit (ver seção Testes)
docs/track-radio.md             # Rollout e regras do Track Radio (MBIDs, proveniência) — leia antes
                                # de mexer em recomendações
PERFORMANCE_LOG.md              # Telemetria Perf.* e achados confirmados — leia antes de otimizar
```

## Endpoints (Minimal APIs, agrupados em `Endpoints/`)

- `AuthEndpoints` (`/api/auth`): registro, login, sessão, `/google/start` + `/google/callback` (OAuth), `/me`.
- `CatalogEndpoints` (`/api/catalog`): `/trending`, `/search`, `/search/overview`, `/search/stream` (**SSE** — emite resultados do banco imediatamente e depois a união enriquecida do provider com dedupe estável), `/artist/{name}`, `/artist/{name}/albums`, `/albums/{provider}/{albumId}/tracks`, `/lyrics`, `/stream/{videoId}`.
- `LibraryEndpoints` (`/api/library` + `/api/playback`, RequireAuthorization): `/likes`, `/likes/toggle`, `/history` (máx. 30 itens por usuário), `/searches`; playback: `/api/playback/resolve` e `/api/playback/availability` (em `PlaybackResolutionEndpoints`).
- `PlaylistEndpoints` (`/api/playlists`, RequireAuthorization): CRUD, `/tracks`, `/tracks/reorder`, `/tracks/{provider}/{externalId}`.
- `RecommendationEndpoints` (`/api/recommendations`, RequireAuthorization): `/` (recomendações do usuário), `/track` (Track Radio por seed), `/events`, `/search-query`.
- `Program.cs` também expõe `/health`. Todos os endpoints passam pelo rate limiter `api` (janela fixa: 120 req/min por usuário/IP, fila 10) e pelo filtro `SerializationMetricsFilter`.

## Serviços

- **AuthService** — registro/login com BCrypt, validação de token Google, emissão de JWT.
- **CatalogRepositoryService** — persistência e consulta do catálogo. Busca filtra termos no PostgreSQL com `ILIKE` escapado antes de ordenar/limitar (não materializar em memória — ver `PERFORMANCE_LOG.md`).
- **TrackRankingService** — ranking de candidatos YouTube por confiança oficial (`OfficialTrustLevel`), score de autenticidade e popularidade, com listas de palavras rejeitadas (karaoke, covers, remix, lyric videos etc.) e paralelas penalizadas (live, demo, parody...). Produz `RankedCandidate` com `CanonicalKey`.
- **RecommendationService** — recomendações por afinidade do usuário (histórico, curtidas, skips) e filtragem de candidatos do Track Radio por jogabilidade (`FilterPlayableTrackRadioCandidatesAsync`, concorrência limitada por semáforo). Cache por usuário com versão invalidável (`recs:ver:{userId}`).
- **IYouTubeProvider / YouTubeProvider** — busca oficial no YouTube, resolução de streams, conversão/validação MP3 (`IsMp3Header`), gates estáticos de concorrência (media lookup 8, album resolution 6, recommendation album seed 4 — não alterar sem ler `PERFORMANCE_LOG.md`).

## Persistência

- PostgreSQL via `ListenDbContext`; **migrations são aplicadas automaticamente no startup** (`db.Database.MigrateAsync()` em `Program.cs`).
- Identidade de faixa: par `(Provider, ExternalId)`; `TrackReference` tem índice único `(UserId, Provider, ExternalId)`. Chave canônica de faixa: `YouTubeProvider.BuildCanonicalTrackKey(artist, title)`.
- Catálogo: `CatalogArtists` (inclui coluna opcional `MusicBrainzArtistMbid`), `CatalogAlbums`, `CatalogTrackItems`, `CatalogTrackSources`.
- Novas colunas/entidades exigem migration EF Core (`dotnet ef migrations add ...`) — não altere o model sem migration.

## Integrações externas

- **ListenBrainz** (`Infrastructure/ListenBrainz/`) — fonte de descoberta do Track Radio via LB Radio. Endpoint público, sem credenciais. Configurado em `ListenBrainzOptions` (seção `ListenBrainz` do appsettings, validada no startup): `TrackRadioEnabled` (default `true`, override via `ListenBrainz__TrackRadioEnabled`), rate gate com intervalo mínimo entre requests (1s), cache 30 min, User-Agent com versão e contato.
- **MusicBrainz** (`MusicBrainzSeedArtistResolver`) — resolve o MBID do artista seed **apenas por match exato** de recording/artist-credit (cache 12h). `docs/track-radio.md`: **nunca atribua MBID por fuzzy match de nome** — se houver evidência ambígua, deixe nulo e o request usa o fallback legado.
- **YouTube** (`YouTubeProvider` via YoutubeExplode) — busca oficial, verificação estrita de título/artista/duração, resolução de streams. **ListenBrainz contribui apenas metadados de descoberta; nunca fornece áudio.**
- **Deezer / MediaLookup** — HttpClients nomeados com timeout curto (4s) usados para enriquecimento/lookup de mídia.
- Todos os HttpClient externos compartilham handler pooled e passam pelo `ExternalHttpMetricsHandler` (telemetria `Perf.External`).

## Sistema de recomendações (Track Radio)

Pipeline (`/api/recommendations/track`): seed de catálogo ou resolução exata pelo ID do YouTube → `MusicBrainzSeedArtistResolver`/MBID curado → sessão de candidatos LB Radio → validação MusicBrainz e resolução oficial estrita no YouTube → exclusões/diversidade → ranking e seleção HTTP. `FilterPlayableTrackRadioCandidatesAsync` não faz parte do caminho atual deste endpoint.

Regras críticas (detalhadas em `docs/track-radio.md` — leia antes de alterar):

- **Proveniência preservada**: cada candidato carrega sua fonte (`TrackRadioCandidateSource.ListenBrainz`) e MBIDs relacionados. Testes verificam isso explicitamente.
- Sem MBID válido do artista seed (UUID), o pipeline retorna vazio com reason (`seed-artist-mbid-unavailable`) e **não** faz descoberta textual.
- A sessão da aplicação conserva o pool recebido e processa no máximo `MaxTrackRadioCandidatesToResolve` itens por lote; seu cursor local não é paginação upstream. A sessão é isolada por usuário, `sessionId` e MBID-semente e expira após duas horas em memória.
- `HasMore` descreve recomendações já resolvidas ainda presentes no buffer; `HasCandidatesToProcess` sinaliza itens ainda não validados do pool recebido e não promete recomendações. `TemporarilyUnavailable` separa falhas externas de uma sessão sem candidatos utilizáveis.
- YouTube 429 é indisponibilidade temporária, nunca “vídeo inexistente”. O API retorna 503 para falha da semente, observa `Retry-After` quando fornecido e interrompe as buscas restantes do lote.
- Resolução de playback passa pelas checagens estritas oficiais de título/artista/duração do YouTube.

## Tratamento de erros

- Configuração inválida **falha no startup** (JWT curto/ausente, ListenBrainz options inválidas — `ValidateOnStart`): não adicione fallbacks silenciosos para configuração obrigatória.
- Endpoints retornam `Results.Ok/Unauthorized/BadRequest` explícitos; resolução de playback devolve `Available: false` + `Reason` em vez de erro para faixa não reproduzível — o Desktop depende disso.
- Falhas de serviços externos não devem derrubar o endpoint: degradam o resultado (ex.: descoberta vazia com `reason`) e são logadas.

## Logs

- Telemetria estruturada `Perf.*`: `Perf.Api`, `Perf.Db`, `Perf.External`, `Perf.ProviderGate`, `Perf.Cache`, `Perf.Serialization`, `Perf.Startup` (ver `PERFORMANCE_LOG.md` para o que cada um registra).
- **Nunca** logar query strings, corpos, identidades, tokens, senhas, hashes ou connection strings — os eventos de performance já excluem esses campos por design; preserve isso.
- Correlação via `X-Correlation-ID` (validado) propaga para API/EF/HTTP externo/cache/serialização.

## Testes

- xUnit em `Listen.Api.Tests/`, com EF Core InMemory e fakes (`FakeYouTubeProvider`, `FakeSource`). `InternalsVisibleTo` permite testar internals.
- Cobertura: pipeline/ranking/availability/configuração do Track Radio, resolução ListenBrainz (`ListenBrainzClientTests`, `ListenBrainzTrackRadioDiscoveryTests`), resolver de MBID (`MusicBrainzSeedArtistResolverTests` — inclui a regra "sem fuzzy match"), comportamento e construção do `RecommendationService`, endpoints de resolução de playback, conversão MP3 (`YtDlpMp3ConversionTests`), `TrackRankingService`.
- Ao mudar provenância, exclusões ou ranking do Track Radio, os testes correspondentes devem ser atualizados junto — eles codificam as regras de `docs/track-radio.md`.
- Os testes usam fakes: **não validam integração real** com ListenBrainz/MusicBrainz/YouTube (ver `../CLAUDE.md`).

## Comandos de build e validação

```powershell
dotnet restore "Listen.slnx"
dotnet build "Listen.slnx"
dotnet test "Listen.slnx"

# PostgreSQL local
docker start listen-postgres

# Migrations
dotnet ef database update --project "Listen.Api\Listen.Api.csproj"

# API em dev (Docker, hot reload) — comando completo no README.md
docker logs -f listen-api-dev
```

Validação mínima antes de encerrar uma mudança: `dotnet build` + `dotnet test`. Mudanças de model/endpoint também exigem exercício real da API (ver `../CLAUDE.md` sobre integrações).

## Regras específicas deste repositório

- Configuração obrigatória sem fallback hardcoded (`JwtConfiguration.LoadAndValidate` é o padrão a seguir).
- Não altere limites dos gates de concorrência (`YouTubeProvider`, semáforos de `RecommendationService`) sem justificativa medido em `PERFORMANCE_LOG.md`.
- Mudanças em `Contracts/` exigem atualização espelhada em `Listen-Desktop/src/services/listenApi.ts` (mesma mudança).
- Mudanças no pipeline de recomendações: leia `docs/track-radio.md` primeiro e preserve proveniência, exclusões e a semântica de `HasMore`.
