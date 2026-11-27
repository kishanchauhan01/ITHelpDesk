# 1. build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY TicketManagement.csproj ./
RUN dotnet restore

COPY . ./
RUN dotnet publish TicketManagement.csproj -c Release -o /app/publish --no-restore

# 2. Runtime stage (smaller image, no SDK)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

# Prepare upload directory and switch to built-in non-root user
RUN mkdir -p /app/uploads && chown -R app:app /app/uploads
USER app

COPY --from=build /app/publish .

ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "TicketManagement.dll"]


