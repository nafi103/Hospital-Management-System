# Stage 1: Build & publish .NET 10 web application
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore dependencies first for Docker layer caching
COPY ["Hospital Management System.csproj", "./"]
RUN dotnet restore "Hospital Management System.csproj"

# Copy application source and publish Release output
COPY . .
RUN dotnet publish "Hospital Management System.csproj" \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

# Stage 2: Minimal ASP.NET Core 10 runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

USER $APP_UID
COPY --from=build --chown=$APP_UID:$APP_UID /app/publish .

ENV ASPNETCORE_ENVIRONMENT=Production
ENV ASPNETCORE_HTTP_PORTS=8080
ENV HospitalSettings__TimeZoneId=Asia/Dhaka

EXPOSE 8080

ENTRYPOINT ["dotnet", "Hospital Management System.dll"]
