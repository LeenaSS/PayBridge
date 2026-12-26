# syntax=docker/dockerfile:1.7
# One parameterised Dockerfile for every .NET service (see build args in docker-compose.yml).

FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
ARG PROJECT_PATH
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props ./
COPY protos/ protos/
COPY src/ src/

# The NuGet cache mount is shared by all service builds, so packages download only once.
# sharing=locked serialises access because compose builds all images in parallel.
RUN --mount=type=cache,id=paybridge-nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet restore "$PROJECT_PATH" && \
    dotnet publish "$PROJECT_PATH" -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
ARG ASSEMBLY_NAME
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    APP_ASSEMBLY=${ASSEMBLY_NAME}.dll
COPY --from=build /app/publish .
# Run as the non-root user that ships with the official image.
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "exec dotnet \"$APP_ASSEMBLY\""]
