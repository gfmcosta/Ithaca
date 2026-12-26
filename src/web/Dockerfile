FROM node:24-slim AS panel
WORKDIR /src
COPY panel/package.json panel/package-lock.json ./
RUN npm ci
COPY panel/ .
RUN npx ng build

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY web/ .
RUN dotnet publish -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN install -d -o 1655 -g 1654 -m 2750 /run/ithaca
WORKDIR /app
COPY --from=build /out .
COPY --from=panel /src/dist ./wwwroot
ENTRYPOINT ["dotnet", "Ithaca.Web.dll"]
