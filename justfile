set windows-shell := ["powershell.exe", "-NoProfile", "-Command"]

build:
    dotnet build DalamudPlugins.sln --configuration Debug

release:
    dotnet build DalamudPlugins.sln --configuration Release

clean:
    dotnet clean DalamudPlugins.sln
