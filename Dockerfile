# Build + run the LCMP chat apps in a Linux container.
# Running inside a container avoids Windows Smart App Control entirely, since SAC
# only governs binaries executed on the Windows host.

# ---- build stage ----------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/Lcmp.Initiator/Lcmp.Initiator.csproj -c Release -o /app \
 && dotnet publish src/Lcmp.Recipient/Lcmp.Recipient.csproj -c Release -o /app \
 && dotnet publish test/Lcmp.Tests/Lcmp.Tests.csproj      -c Release -o /app

# ---- runtime stage --------------------------------------------------------
FROM mcr.microsoft.com/dotnet/runtime:8.0
WORKDIR /app
COPY --from=build /app/ ./

# ENTRYPOINT is "dotnet", so the command is just the DLL to run plus its args:
#   docker run lcmp recipient.dll --nick bob
#   docker run lcmp initiator.dll --target bob --nick alice
#   docker run lcmp Lcmp.Tests.dll
ENTRYPOINT ["dotnet"]
