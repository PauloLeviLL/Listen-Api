# Listen-Api

Backend da plataforma **Listen** em **C# (.NET 11.0)** com **ASP.NET Core Minimal APIs** e **Entity Framework Core + PostgreSQL**, fornecendo autenticacao (JWT e Google OAuth), catalogo, busca via SSE, perfis de artistas, recomendacoes, biblioteca, playlists, historico e letras.

## Arquitetura e Responsabilidades

- **Listen-Api:** Camada de servicos, autenticacao, regras de negocio, integracoes externas e persistencia relacional no PostgreSQL. Nao contem arquivos do frontend desktop.
- **Organizacao em `Listen.Api/`:**
  - `Program.cs` e `Infrastructure/Security/JwtConfiguration.cs` — Inicializacao, validacao centralizada obrigatoria de `Auth:JwtSecret` (minimo 32 caracteres, sem fallback hardcoded), EF Core migrations, CORS, Rate Limiting e autenticacao JWT.
  - `Endpoints/` — `AuthEndpoints`, `CatalogEndpoints`, `LibraryEndpoints`, `PlaylistEndpoints`, `RecommendationEndpoints`.
  - `Services/` — `AuthService`, `CatalogRepositoryService`, `RecommendationService`, `TrackRankingService`.
  - `Domain/` e `Contracts/` — Entidades persistidas e contratos DTO de requisicao/resposta.
  - `Infrastructure/Persistence/` e `Infrastructure/Providers/` — `ListenDbContext` e `YouTubeProvider`.
  - `Migrations/` — Historico de migracoes do banco de dados.

## Configuracao, Segredos e Seguranca

O projeto prioriza o sistema nativo de configuracao do .NET (`appsettings.json`, `appsettings.Development.json` ignorado no Git, **User Secrets** para desenvolvimento local e **variaveis de ambiente** em containers/hospedagem), sem criar arquivos `.env` na API:

- `Auth:JwtSecret` / `Auth__JwtSecret` (**obrigatoria**, secreta, minimo de 32 caracteres): assinatura e validacao dos tokens JWT. A API falha explicitamente na inicializacao caso ausente ou curta.
- `ConnectionStrings__DefaultConnection` (**obrigatoria**, secreta): string de conexao do PostgreSQL (ex.: `Host=host.docker.internal;Port=5432;Database=listendb;Username=listen;Password=...` no container ou `Host=localhost;Port=5432;...` no host).
- `Auth:GoogleClientId` / `Auth__GoogleClientId` e `Auth:GoogleClientSecret` / `Auth__GoogleClientSecret` (necessarias para o login Google): validacao de token/troca de codigo OAuth no backend.
- `Auth:Issuer`, `Auth:Audience` e `Cors:AllowedOrigins` (opcionais): emissor, audiencia do JWT e origens adicionais permitidas.

Nunca commite segredos reais no Git e nao registre senhas, hashes, tokens ou connection strings em logs ou respostas de erro.

## Comandos Frequentes

``powershell
# 1. Subir / iniciar PostgreSQL no Docker
docker start listen-postgres
# (ou, caso ainda nao exista o container: docker compose -f Listen.Api\docker-compose.yml up -d)

# 2. Configurar User Secrets localmente (quando executar fora do container ou montar user secrets)
dotnet user-secrets init --project "Listen.Api\Listen.Api.csproj"
dotnet user-secrets set "Auth:JwtSecret" "sua-chave-jwt-com-32-ou-mais-caracteres" --project "Listen.Api\Listen.Api.csproj"
dotnet user-secrets list --project "Listen.Api\Listen.Api.csproj"

# 3. Restaurar, compilar, rodar testes e aplicar migrations do EF Core
dotnet restore "Listen.slnx"
dotnet build "Listen.slnx"
dotnet test "Listen.slnx"
dotnet ef database update --project "Listen.Api\Listen.Api.csproj"

# 4. Subir a API em desenvolvimento no Docker com hot reload (dotnet watch)
docker rm -f listen-api-dev
cd "C:\Users\paulo\OneDrive\Documentos\Projetos\Listen-Api"
docker run -d --name listen-api-dev -p 5000:8080 `
  -v "C:\Users\paulo\OneDrive\Documentos\Projetos\Listen-Desktop:/app" `
  -w /app `
  -e ASPNETCORE_URLS="http://+:8080" `
  -e ConnectionStrings__DefaultConnection="Host=host.docker.internal;Port=5432;Database=listendb;Username=listen;Password=listen_dev_password" `
  -e Auth__JwtSecret="sua-chave-jwt-com-32-ou-mais-caracteres" `
  -e Auth__GoogleClientId="seu-google-client-id" `
  -e Auth__GoogleClientSecret="seu-google-client-secret" `
  [mcr.microsoft.com/dotnet/sdk:11.0](https://mcr.microsoft.com/dotnet/sdk:11.0) dotnet watch run --project Listen.Api/Listen.Api.csproj --no-launch-profile

docker logs -f listen-api-dev