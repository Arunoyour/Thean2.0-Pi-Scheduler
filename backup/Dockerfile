FROM mcr.microsoft.com/dotnet/runtime:9.0-bookworm-slim
WORKDIR /app
COPY publish/ ./
ENTRYPOINT ["dotnet", "SqlScriptBackup.dll"]
