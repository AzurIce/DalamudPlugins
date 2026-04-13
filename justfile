set windows-shell := ["powershell.exe", "-Command"]

dalamud := "C:\\Users\\xiaob\\AppData\\Roaming\\XIVLauncherCN\\addon\\Hooks\\dev"

build:
    $env:DALAMUD_HOME="{{dalamud}}"; dotnet build --configuration Debug -p:Platform=x64

release:
    $env:DALAMUD_HOME="{{dalamud}}"; dotnet build --configuration Release -p:Platform=x64

clean:
    dotnet clean
