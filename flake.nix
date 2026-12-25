{
  description = "FFXIV Dalamud Plugins development environment";

  inputs = {
    nixpkgs.url = "github:NixOS/nixpkgs/nixos-unstable";
    flake-utils.url = "github:numtide/flake-utils";
  };

  outputs =
    {
      self,
      nixpkgs,
      flake-utils,
    }:
    flake-utils.lib.eachDefaultSystem (
      system:
      let
        pkgs = import nixpkgs { inherit system; };

        # .NET SDK pinned by global.json (10.0.1xx).
        dotnetSdk = pkgs.dotnet-sdk_10;
      in
      {
        devShells.default = pkgs.mkShell {
          buildInputs = [
            dotnetSdk
            pkgs.just
            pkgs.python3
          ];

          DOTNET_CLI_TELEMETRY_OPTOUT = "1";
          DOTNET_NOLOGO = "1";

          # Auto-detect Dalamud dev files: newest version under ~/.eorzea/dalamud/Hooks.
          shellHook = ''
            if [ -z "$DALAMUD_HOME" ]; then
              hooks="$HOME/.eorzea/dalamud/Hooks"
              if [ -d "$hooks" ]; then
                latest=$(ls -1 "$hooks" | sort -V | tail -n1)
                if [ -n "$latest" ] && [ -f "$hooks/$latest/Dalamud.dll" ]; then
                  export DALAMUD_HOME="$hooks/$latest"
                fi
              fi
            fi

            echo "Dotnet SDK: $(dotnet --version)"
            if [ -n "$DALAMUD_HOME" ]; then
              echo "DALAMUD_HOME: $DALAMUD_HOME"
            else
              echo "Set DALAMUD_HOME when Dalamud is not installed in a default location."
            fi
          '';
        };
      }
    );
}
