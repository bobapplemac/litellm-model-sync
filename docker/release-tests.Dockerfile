FROM mcr.microsoft.com/dotnet/sdk:10.0
WORKDIR /src
ENV NUGET_PACKAGES=/nuget
COPY global.json LiteLlmModelSync.slnx ./
COPY src/LiteLlmModelSync/LiteLlmModelSync.csproj src/LiteLlmModelSync/
COPY tests/LiteLlmModelSync.Tests/LiteLlmModelSync.Tests.csproj tests/LiteLlmModelSync.Tests/
RUN dotnet restore LiteLlmModelSync.slnx
