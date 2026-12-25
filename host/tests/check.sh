#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p .artifacts
proof=$(mktemp -d "$PWD/.artifacts/stock-host.XXXXXXXX")
tag="cshells-regression:${proof##*.}"
platform=$(docker version --format '{{.Server.Os}}/{{.Server.Arch}}')
container=
server=
network=
cleanup() {
    if [[ -n "$container" ]]; then docker rm -f "$container" >/dev/null; fi
    if [[ -n "$server" ]]; then docker rm -f "$server" >/dev/null; fi
    docker image rm "$tag" >/dev/null 2>&1 || true
}
trap cleanup EXIT
if [[ -n "${STOCK_HOST_LAYOUT:-}" ]]; then
    cp -R "$STOCK_HOST_LAYOUT" "$proof/base"
else
    docker buildx build --platform "$platform" --provenance=false -f CShells.Host/Dockerfile \
        --output "type=oci,dest=$proof/base,tar=false" .
fi
dotnet tool install ValenceWorks.Rivetline.Cli --version 1.4.0 --tool-path "$proof/cli" --configfile NuGet.Config
dotnet restore tests/Hello --locked-mode --configfile NuGet.Config
dotnet pack tests/Hello --no-restore -p:PackageVersion=1.0.0 -c Release -o "$proof/feed"
mkdir "$proof/context"
cat > "$proof/context/shells.json" <<'JSON'
{"CShells":{"Shells":{"default":{"Values":{"Route":"demo"},"Configuration":{"WebRouting":{"Path":"$value:Route"}},"Features":{"Hello":true}},"root":{"Configuration":{"WebRouting":{"Path":""}},"Features":{"CatchAll":true}}}}}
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

fetch() {
    docker exec "$container" bash -ec '
        exec 3<>/dev/tcp/127.0.0.1/8080
        printf "GET %s HTTP/1.0\r\nHost: localhost\r\n\r\n" "$1" >&3
        cat <&3' bash "$1" | tr -d '\r' > response.http
    if ! grep -q '^HTTP/1\.[01] 200 ' response.http; then
        echo "GET $1 failed: $(head -1 response.http)" >&2
        return 1
    fi
}

verify() {
    container=$(docker run --network "${network:-none}" --pull never -d "$@" "$tag")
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
    if [[ -n "$network" ]]; then
        docker cp "$container:/app/.nuplane/startup.lock.json" combined.json
        jq -e --slurpfile baked profile/nuplane.lock.json '
            (.packages | map(select(.feed == "baked")) | sort_by(.id)) ==
            ($baked[0].packages | sort_by(.id)) and
            (.packages | map(select(.feed != "baked")) | map(.id | ascii_downcase)) == ["cshells.host.tests.hello"]
        ' combined.json
    else
        diff -u expected.txt actual.txt
    fi
    fetch /demo/hello
    grep -Fx 'Hello from a NuGet feature.' response.http
    # Files from the package's wwwroot use the address the .NET SDK gives them.
    fetch /_content/CShells.Host.Tests.Hello/hello.css
    grep -qi '^Content-Type: text/css' response.http
    grep -Fx 'body { color: navy; }' response.http
    fetch /any/page
    grep -Fx 'hello.css in web root: True' response.http
    # The SDK packs scoped CSS under a fingerprinted name and records the plain address in its map.
    if [[ -z "$network" ]]; then
        fetch /_content/CShells.Host.Tests.Hello/CShells.Host.Tests.Hello.bundle.scp.css
        grep -F 'color: teal' response.http
    fi
    docker rm -f "$container" >/dev/null
    container=
}

verify
# Kubernetes probes the HTTP endpoint without running Docker HEALTHCHECK.
# Slow application setup must outlive the readiness result's freshness interval.
container=$(docker run --network none --no-healthcheck -e TEST_SLOW_SHELL=1 -d "$tag")
for _ in {1..30}; do
    if docker exec "$container" bash -ec '
        exec 3<>/dev/tcp/127.0.0.1/8080
        printf "GET /health/ready HTTP/1.0\r\nHost: localhost\r\n\r\n" >&3
        cat <&3' >ready.http 2>/dev/null && grep -q '^HTTP/1\.[01] 200 ' ready.http; then break; fi
    sleep 1
done
grep -q '^HTTP/1\.[01] 200 ' ready.http
tail -1 ready.http | jq -e '. == {"status":"ready"}'
docker rm -f "$container" >/dev/null
container=

# An operator may already have the workaround configured.
verify -e Nuplane__Loading__SharedAssemblies__0__Name=cshells.abstractions \
       -e Nuplane__Loading__SharedAssemblies__0__MajorVersion=0

# A startup profile cannot replace baked packages, even with no network.
cat >startup.json <<'JSON'
{"feeds":[{"id":"23456789-0000-0000-0000-000000000001","serviceIndex":"https://example.invalid/index.json"}],"packages":[{"sourceId":"23456789-0000-0000-0000-000000000001","id":"CShells.Host.Tests.Hello","version":"2.0.0"}]}
JSON
reject() {
    container=$(docker run --network none --ulimit core=0 -d -v "${2:-$PWD/startup.json:/app/profile/startup.json:ro}" "$tag")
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
mkdir -p partial/packages
reject 'A package profile requires both' "$PWD/partial:/app/profile:ro"
echo '{}' >partial/nuplane.lock.json
reject 'A package profile requires both' "$PWD/partial:/app/profile:ro"
mv partial/nuplane.lock.json partial/profile-desired.json
reject 'A package profile requires both' "$PWD/partial:/app/profile:ro"
reject 'cannot change a baked package'
jq '.feeds[0].serviceIndex="http://example.invalid/index.json"' startup.json >invalid.json
mv invalid.json startup.json
reject 'Use unique HTTPS feeds'

jq '.feeds[0].serviceIndex="https://localhost:8443/index.json" |
    .feeds[0].credentialVariable="TEST_STARTUP_FEED" |
    .packages[0].id="Test.Addition"' startup.json >missing.json
mv missing.json startup.json
reject 'Supply the deployment credential variable TEST_STARTUP_FEED'

# Move only the extension to an isolated HTTPS feed. The same route now depends
# on startup restore and all original transitive pins must remain unchanged.
container=$(docker create "$tag")
docker cp "$container:/app/profile" profile
docker rm "$container" >/dev/null
container=
id=cshells.host.tests.hello
mkdir -p "https/flat/$id/1.0.0"
mv "profile/packages/$id.1.0.0.nupkg" "https/flat/$id/1.0.0/"
# Packages made with .NET 8 and earlier have only the asset list, not this endpoint map.
zip -qd "https/flat/$id/1.0.0/$id.1.0.0.nupkg" build/Microsoft.AspNetCore.StaticWebAssetEndpoints.props
for file in profile/profile-desired.json profile/nuplane.lock.json; do
    jq --arg id "$id" '.packages |= map(select((.id|ascii_downcase) != $id))' "$file" >updated.json
    mv updated.json "$file"
done
jq '.packages[0].version="1.0.0" | .packages[0].id="CShells.Host.Tests.Hello"' startup.json >profile/startup.json
echo '{"version":"3.0.0","resources":[{"@id":"https://localhost:8443/flat/","@type":"PackageBaseAddress/3.0.0"}]}' >https/index.json
echo '{"versions":["1.0.0"]}' >"https/flat/$id/index.json"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=localhost -addext subjectAltName=DNS:localhost \
    -keyout key.pem -out ca.pem 2>/dev/null
server=$(docker run -d --network none -v "$PWD/https:/feed:ro" \
    -v "$PWD/key.pem:/key.pem:ro" -v "$PWD/ca.pem:/ca.pem:ro" -w /feed python:3.13-alpine@sha256:2dafa4c95926379dcc636436837cce19e084c7c42cf65f141e011529febca06e python -c '
import base64, http.server, ssl
class Handler(http.server.SimpleHTTPRequestHandler):
    def do_GET(self):
        if self.headers.get("Authorization") != "Basic " + base64.b64encode(b"fixture:sample").decode():
            self.send_response(401)
            self.send_header("WWW-Authenticate", "Basic realm=fixture")
            self.end_headers()
            return
        super().do_GET()
server = http.server.ThreadingHTTPServer(("", 8443), Handler)
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain("/ca.pem", "/key.pem")
server.socket = context.wrap_socket(server.socket, server_side=True)
server.serve_forever()')
network="container:$server"
verify -v "$PWD/profile:/app/profile:ro" -v "$PWD/ca.pem:/ca.pem:ro" -e SSL_CERT_FILE=/ca.pem -e TEST_STARTUP_FEED=fixture:sample
