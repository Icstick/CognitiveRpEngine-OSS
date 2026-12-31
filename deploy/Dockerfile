# Multi-stage .NET 10 container image for CognitiveRpEngine (Workbench + OneBot Companion)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props CognitiveRpEngine.slnx ./
COPY src/ ./src/
COPY data/ ./data/
COPY examples/ ./examples/

RUN dotnet publish src/Workbench/CognitiveRp.Workbench.csproj \
    -c Release \
    -o /app/publish \
    --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# Install tzdata + curl for local-timezone circadian schedules & Docker healthcheck
RUN apt-get update && apt-get install -y --no-install-recommends tzdata curl \
    && rm -rf /var/lib/apt/lists/*

ENV TZ=Asia/Shanghai \
    ASPNETCORE_URLS=http://0.0.0.0:18001 \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_gcServer=0 \
    COGNITIVE_GATEWAY=deepseek \
    COGNITIVE_MODEL=deepseek-chat \
    COGNITIVE_PRECORTEX_MODEL=deepseek-chat \
    COGNITIVE_M2V_WEIGHTS_PATH=/app/data/m2v_bge_zh_256.bin \
    COGNITIVE_CEPACK_PATH=/app/examples/chihiro_sample.cepack

COPY LICENSE NOTICE ./
COPY --from=build /app/publish ./
COPY --from=build /src/data /app/data
COPY --from=build /src/examples /app/examples

RUN mkdir -p /data /data/reviews

EXPOSE 18001

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD curl -fsS http://127.0.0.1:18001/health || exit 1

ENTRYPOINT ["dotnet", "CognitiveRp.Workbench.dll"]
CMD ["--db=/data/cognitive_rp.db", "--dpo-key=/data/dpo_staging.key", "--sleep-review-dir=/data/reviews", "--strip-outbound-brackets"]
