# syntax=docker/dockerfile:1

FROM ubuntu:24.04 AS python-builder
ENV DEBIAN_FRONTEND=noninteractive

RUN rm -f /etc/apt/apt.conf.d/docker-clean \
    && echo 'Binary::apt::APT::Keep-Downloaded-Packages "true";' > /etc/apt/apt.conf.d/keep-cache
RUN --mount=type=cache,target=/var/cache/apt,sharing=locked \
    --mount=type=cache,target=/var/lib/apt,sharing=locked \
    apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates \
        gcc \
        libc6-dev \
        python3.12-dev \
        python3.12-venv \
        python3-pip

RUN python3.12 -m venv /opt/venv
COPY requirements.txt /tmp/requirements.txt
RUN --mount=type=cache,target=/root/.cache/pip \
    /opt/venv/bin/pip install --upgrade pip \
    && /opt/venv/bin/pip install -r /tmp/requirements.txt


FROM --platform=$BUILDPLATFORM ubuntu:24.04 AS bof-builder
ENV DEBIAN_FRONTEND=noninteractive

RUN rm -f /etc/apt/apt.conf.d/docker-clean \
    && echo 'Binary::apt::APT::Keep-Downloaded-Packages "true";' > /etc/apt/apt.conf.d/keep-cache
RUN --mount=type=cache,target=/var/cache/apt,sharing=locked \
    --mount=type=cache,target=/var/lib/apt,sharing=locked \
    apt-get update && apt-get install -y --no-install-recommends \
        gcc-mingw-w64-i686 \
        gcc-mingw-w64-x86-64 \
        make

WORKDIR /bofs
COPY athena/mythic/agent_functions/misc_bofs ./misc_bofs
COPY athena/mythic/agent_functions/outflank_bofs ./outflank_bofs
COPY athena/mythic/agent_functions/trusted_sec_bofs ./trusted_sec_bofs
COPY athena/mythic/agent_functions/trusted_sec_remote_bofs ./trusted_sec_remote_bofs

RUN set -eux; \
    for makefile in $(find /bofs -name Makefile | sort); do \
        make -C "$(dirname "$makefile")"; \
    done


FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS runtime
ENV DEBIAN_FRONTEND=noninteractive \
    PYTHONUNBUFFERED=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_GENERATE_ASPNET_CERTIFICATE=false \
    DOTNET_NOLOGO=1 \
    DOTNET_ROLL_FORWARD=Major \
    PATH="/opt/venv/bin:/root/.dotnet/tools:${PATH}"

WORKDIR /Mythic

RUN rm -f /etc/apt/apt.conf.d/docker-clean \
    && echo 'Binary::apt::APT::Keep-Downloaded-Packages "true";' > /etc/apt/apt.conf.d/keep-cache
RUN --mount=type=cache,target=/var/cache/apt,sharing=locked \
    --mount=type=cache,target=/var/lib/apt,sharing=locked \
    apt-get update && apt-get install -y --no-install-recommends \
        python3 \
        python3.12 \
        git

COPY --from=python-builder /opt/venv /opt/venv

# Obfuscation uses our seeded fork of Obfuscar rather than the NuGet release. GitVersion.MsBuild is
# disabled because shallow clones lack branch history/tags; an explicit version pins the local package
# so dotnet tool install cannot fall back to a newer upstream Obfuscar.GlobalTool from nuget.org.
ARG OBFUSCAR_REPO=https://github.com/checkymander/Obfuscar-custom.git
ARG OBFUSCAR_REF=seeded-obfuscation
ARG OBFUSCAR_VERSION=2.2.50-seeded
RUN git clone --depth 1 --recurse-submodules --branch ${OBFUSCAR_REF} ${OBFUSCAR_REPO} /tmp/obfuscar \
    && sed -i 's|\\BAML\\|\\Baml\\|g' /tmp/obfuscar/Baml/Baml.csproj \
    && dotnet pack /tmp/obfuscar/GlobalTools/GlobalTools.csproj -c Release -p:TargetFramework=net9.0 \
       -p:DisableGitVersionTask=true -p:GenerateGitVersionInformation=false \
       -p:WriteVersionInfoToBuildLog=false -p:UpdateAssemblyInfo=false \
       -p:Version=${OBFUSCAR_VERSION} -o /tmp/obfuscar-feed \
    && dotnet tool install -g --source /tmp/obfuscar-feed Obfuscar.GlobalTool --version "${OBFUSCAR_VERSION}" \
    && rm -rf /tmp/obfuscar /tmp/obfuscar-feed

# Pre-restore NuGet packages in a cached layer before copying full source
COPY --parents athena/agent_code/*/*.csproj ./
RUN dotnet new sln -n restore -o /tmp/restore \
    && dotnet sln /tmp/restore add athena/agent_code/*/*.csproj \
    && dotnet restore /tmp/restore \
    && dotnet restore athena/agent_code/AthenaCore/AthenaCore.csproj -p:WindowsService=True \
    && rm -rf /tmp/restore \
    && find athena/agent_code -type d -name obj -prune -exec rm -rf {} +

COPY . .

COPY --from=bof-builder /bofs /opt/bofs
COPY --from=bof-builder /bofs/misc_bofs ./athena/mythic/agent_functions/misc_bofs
COPY --from=bof-builder /bofs/outflank_bofs ./athena/mythic/agent_functions/outflank_bofs
COPY --from=bof-builder /bofs/trusted_sec_bofs ./athena/mythic/agent_functions/trusted_sec_bofs
COPY --from=bof-builder /bofs/trusted_sec_remote_bofs ./athena/mythic/agent_functions/trusted_sec_remote_bofs

CMD ["python3", "/Mythic/main.py"]
