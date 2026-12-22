# syntax=docker/dockerfile:1
# API + Blazor WASM PWA in one image; EF migrations shipped as a separate bundle image.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props HisobNavo.slnx ./
COPY src/ src/
RUN dotnet restore src/HisobNavo.Api/HisobNavo.Api.csproj
RUN dotnet publish src/HisobNavo.Api/HisobNavo.Api.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM build AS migrations
RUN dotnet tool install --global dotnet-ef --version "10.*"
ENV PATH="${PATH}:/root/.dotnet/tools"
RUN dotnet ef migrations bundle -p src/HisobNavo.Infrastructure -s src/HisobNavo.Api -o /out/efbundle --self-contained -r linux-x64

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0 AS migrate
COPY --from=migrations /out/efbundle /efbundle
ENTRYPOINT ["/efbundle"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true
COPY --from=build /app/publish .
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "HisobNavo.Api.dll"]
