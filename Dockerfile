FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY global.json ./
COPY src/LiteLlmModelSync/ ./src/LiteLlmModelSync/
RUN dotnet publish src/LiteLlmModelSync/LiteLlmModelSync.csproj -c Release -a "$TARGETARCH" -o /out --no-self-contained /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /out/ ./
COPY --chmod=755 docker/litellm-model-sync /usr/local/bin/litellm-model-sync
USER $APP_UID
ENTRYPOINT ["litellm-model-sync"]
