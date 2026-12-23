#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p .artifacts
proof=$(mktemp -d "$PWD/.artifacts/stock-host.XXXXXXXX")
tag="cshells-regression:${proof##*.}"
platform=$(docker version --format '{{.Server.Os}}/{{.Server.Arch}}')
container=
cleanup() {
    if [[ -n "$container" ]]; then docker rm -f "$container" >/dev/null; fi
    docker image rm "$tag" >/dev/null 2>&1 || true
}
trap cleanup EXIT
docker buildx build --platform "$platform" --provenance=false -f CShells.Host/Dockerfile \
    --output "type=oci,dest=$proof/base,tar=false" .
dotnet tool install ValenceWorks.Rivetline.Cli --version 1.3.0 --tool-path "$proof/cli" --configfile NuGet.Config
dotnet restore tests/Hello --locked-mode --configfile NuGet.Config
dotnet pack tests/Hello --no-restore -p:PackageVersion=1.0.0 -c Release -o "$proof/feed"
mkdir "$proof/context"
cat > "$proof/context/shells.json" <<'JSON'
{"CShells":{"Shells":{"default":{"Values":{"Route":"demo"},"Configuration":{"WebRouting":{"Path":"$value:Route"}},"Features":{"Hello":true}}}}}
JSON
cat > "$proof/NuGet.Config" <<'XML'
<configuration>
  <packageSources><clear/><add key="local" value="feed"/><add key="public" value="https://api.nuget.org/v3/index.json"/></packageSources>
  <packageSourceMapping><clear/><packageSource key="local"><package pattern="CShells.Host.Tests.Hello"/></packageSource><packageSource key="public"><package pattern="*"/></packageSource></packageSourceMapping>
</configuration>
XML
jq -n --arg platform "$platform" \
    --arg digest "$(jq -er '.manifests[0].digest' "$proof/base/index.json")" '{
    schemaVersion: 1, targets: [{
        name: "hello", platform: $platform, baseLayout: "base", baseImage: ("localhost/cshells-host@" + $digest),
        context: "context", packages: {"CShells.Host.Tests.Hello":"1.0.0"}, nuGetConfig: "NuGet.Config",
        assembly: {files: {"shells.json": "/app/profile/shells.json"},
                   packagesTo: "/app/profile/packages", nuplaneTo: "/app/profile"}
    }]
}' > "$proof/recipe.json"
cd "$proof"
cli/rivetline build --recipe recipe.json --output image --load --tag "hello=$tag"
jq -e '.targets[0].nuGetLock.dependencies["net10.0"] |
       .["CShells.Host.Tests.Hello"].type == "Direct" and
       .["CShells.Abstractions"].type == "Transitive" and
       .["CShells.AspNetCore.Abstractions"].type == "Transitive"' image/distribution.lock.json >/dev/null

verify() {
    container=$(docker run --network none --pull never -d "$@" "$tag")
    for _ in {1..60}; do
        state=$(docker inspect -f '{{if .State.Running}}{{.State.Health.Status}}{{else}}exited{{end}}' "$container")
        [[ "$state" == starting ]] || break
        sleep 1
    done
    if [[ "$state" != healthy ]]; then
        docker logs "$container" >&2
        return 1
    fi
    # Compare every baked filename to the resolved graph. Filtering out the
    # contract packages would otherwise make this regression pass by accident.
    jq -r '.targets[0].nuGetLock.dependencies["net10.0"] | to_entries[] |
           (.key + "." + .value.resolved + ".nupkg" | ascii_downcase)' \
        image/distribution.lock.json | sort > expected.txt
    docker exec "$container" ls -1 /app/profile/packages | sort > actual.txt
    diff -u expected.txt actual.txt
    docker exec "$container" bash -ec '
        exec 3<>/dev/tcp/127.0.0.1/8080
        printf "GET /demo/hello HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n" >&3
        cat <&3' > hello.http
    grep -q '^HTTP/1\.[01] 200 ' hello.http
    grep -Fx 'Hello from a NuGet feature.' hello.http
    docker rm -f "$container" >/dev/null
    container=
}

verify
# An operator may already have the workaround configured.
verify -e Nuplane__Loading__SharedAssemblies__0__Name=cshells.abstractions \
       -e Nuplane__Loading__SharedAssemblies__0__MajorVersion=0

# A startup profile cannot replace baked packages, even with no network.
cat >startup.json <<'JSON'
{"feeds":[{"id":"23456789-0000-0000-0000-000000000001","serviceIndex":"https://example.invalid/index.json"}],"packages":[{"sourceId":"23456789-0000-0000-0000-000000000001","id":"CShells.Host.Tests.Hello","version":"2.0.0"}]}
JSON
reject() {
    container=$(docker run --network none --ulimit core=0 -d -v "$PWD/startup.json:/app/profile/startup.json:ro" "$tag")
    for _ in {1..30}; do
        docker logs "$container" >rejected.log 2>&1
        if grep -F "$1" rejected.log; then
            docker rm -f "$container" >/dev/null
            container=
            return
        fi
        sleep 1
    done
    cat rejected.log >&2
    return 1
}
reject 'cannot change a baked package'
jq '.feeds[0].serviceIndex="http://example.invalid/index.json"' startup.json >invalid.json
mv invalid.json startup.json
reject 'Use unique HTTPS feeds'
