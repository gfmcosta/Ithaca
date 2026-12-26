FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish -c Release -o /out

FROM docker:29-cli AS docker

FROM mcr.microsoft.com/dotnet/aspnet:10.0
COPY --from=docker /usr/local/bin/docker /usr/local/bin/docker
COPY --from=docker /usr/local/libexec/docker/cli-plugins/docker-buildx /usr/local/libexec/docker/cli-plugins/docker-buildx
RUN install -d -o 1655 -g 1654 -m 2750 /run/ithaca && install -d -o 1655 -g 1654 -m 700 /data
WORKDIR /app
COPY --from=build /out .
ENTRYPOINT ["dotnet", "Ithaca.Executor.dll"]
