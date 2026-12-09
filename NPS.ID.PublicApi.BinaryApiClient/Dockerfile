FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY NPS.ID.PublicApi.BinaryApiClient/ NPS.ID.PublicApi.BinaryApiClient/
RUN dotnet publish NPS.ID.PublicApi.BinaryApiClient -c Release -r linux-x64 --self-contained false -o /out

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /out .
# mount points for the control folder and recordings; writable by the non-root user
RUN mkdir -p /control /data/sessions && chown app:app /control /data /data/sessions
USER app
ENTRYPOINT ["dotnet","NPS.ID.PublicApi.BinaryApiClient.dll"]
