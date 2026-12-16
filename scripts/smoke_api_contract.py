"""Чистый запуск собранного ASP.NET Core API и HTTP-проверка на loopback, без БД."""
import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
from urllib.error import HTTPError
from urllib.request import ProxyHandler, Request, build_opener

ROOT = Path(__file__).resolve().parents[1]
HTTP = build_opener(ProxyHandler({}))
ROUTE = "/api/v1/stand/scenarios/"
BOOKING_PATHS = ("/api/v1/bookings", "/api/v1/stand/bookings")
BOOKING_BODY = b'{"organization":"stand-club-a","slot":"stand-slot-1"}'


def isolated_environment(environment):
    def is_host_override(key):
        normalized = key.lower().removeprefix("aspnetcore_").removeprefix("dotnet_")
        return normalized in {"urls", "http_ports", "https_ports", "forwardedheaders_enabled"} or (
            normalized.replace("__", ":").startswith("kestrel:endpoints")
        )

    env = {key: value for key, value in os.environ.items() if not is_host_override(key)}
    return {**env, "ASPNETCORE_ENVIRONMENT": environment, "DOTNET_ENVIRONMENT": environment,
            "Logging__LogLevel__Microsoft.Hosting.Lifetime": "Information"}


@contextmanager
def start_api(dotnet, assembly, environment, address="127.0.0.1"):
    env = isolated_environment(environment)
    # Случайный loopback-порт, без захвата чужого сервиса или настройки прокси.
    with tempfile.TemporaryDirectory(prefix="migo-http-") as directory:
        log_path = Path(directory) / "host.log"
        with log_path.open("wb") as writer:
            process = subprocess.Popen(
                [dotnet, str(assembly), "--urls", f"http://{address}:0"], cwd=ROOT,
                env=env, stdin=subprocess.DEVNULL, stdout=writer, stderr=subprocess.STDOUT,
            )
        deadline = time.monotonic() + 15
        try:
            while time.monotonic() < deadline:
                startup = log_path.read_text(encoding="utf-8", errors="replace")
                if process.poll() is not None:
                    raise AssertionError(f"Хост {environment} завершился при запуске:\n{startup}")
                match = re.search(rf"Now listening on: (http://{re.escape(address)}:\d+)", startup)
                if match:
                    yield match.group(1)
                    return
                time.sleep(0.05)
            raise AssertionError(f"Хост {environment} не стартовал за 15 секунд:\n{startup}")
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def request_json(base, path, status, media_type, headers=None, *, data=None):
    try:
        response = HTTP.open(Request(base + path, headers=headers or {}, data=data), timeout=5)
    except HTTPError as error:
        response = error
    with response:
        assert response.status == status, (path, response.status, status)
        assert response.headers.get_content_type() == media_type, (path, response.headers)
        return json.load(response)


def check_problem(base, path, status, code, headers=None, *, data=None):
    problem = request_json(base, path, status, "application/problem+json", headers, data=data)
    assert set(problem) == {"type", "title", "status", "code", "traceId"}, problem
    assert (problem["type"], problem["status"], problem["code"]) == ("about:blank", status, code), problem
    assert problem["title"] and problem["traceId"], problem


def check_no_booking_http(base):
    for path in BOOKING_PATHS:
        check_problem(base, path, 404, "not_found", {"Content-Type": "application/json"}, data=BOOKING_BODY)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dotnet", default="dotnet", help="Путь к .NET SDK, если он не в PATH")
    parser.add_argument("--configuration", default="Release", choices=("Release", "Debug"))
    args = parser.parse_args()
    assembly = ROOT / f"src/api/bin/{args.configuration}/net10.0/MiGO.Api.dll"
    if not assembly.is_file():
        parser.error("Сначала соберите MiGO.slnx, например командой dotnet test в выбранной конфигурации")

    with start_api(args.dotnet, assembly, "InternalStand") as base:
        for scenario in ("ready", "empty"):
            assert request_json(base, ROUTE + scenario, 200, "application/json") == {
                "id": scenario, "mode": "synthetic", "state": scenario,
            }
        check_problem(base, ROUTE + "Missing", 400, "invalid_scenario_id")
        check_problem(base, ROUTE + "missing", 404, "scenario_not_found")
        schema = request_json(base, "/openapi/v1.json", 200, "application/json")
        assert schema["openapi"].startswith("3.1.") and schema["info"]["version"] == "v1", schema["info"]
        assert set(schema["paths"]) == {ROUTE + "{scenarioId}"}, schema["paths"]
        path = schema["paths"][ROUTE + "{scenarioId}"]
        assert set(path) == {"get"}, path
        responses = path["get"]["responses"]
        assert "application/json" in responses["200"]["content"]
        assert all("application/problem+json" in responses[str(status)]["content"] for status in (400, 404, 500))
        for path in (ROUTE + "ready", "/openapi/v1.json"):
            check_problem(base, path, 404, "not_found", {"Host": "synthetic.invalid"})
            check_problem(base, path, 404, "not_found", {"Forwarded": "for=127.0.0.1"})
            check_problem(base, path, 404, "not_found", {"X-Forwarded-Host": "localhost"})
        check_no_booking_http(base)

    with start_api(args.dotnet, assembly, "InternalStand", "[::1]") as base:
        assert request_json(base, ROUTE + "ready", 200, "application/json")["mode"] == "synthetic"
        assert request_json(base, "/openapi/v1.json", 200, "application/json")["info"]["version"] == "v1"
        check_no_booking_http(base)

    with start_api(args.dotnet, assembly, "Production") as base:
        check_problem(base, ROUTE + "ready", 404, "not_found")
        check_problem(base, "/openapi/v1.json", 404, "not_found")
        check_no_booking_http(base)

    # Конфигурации намеренно указывают только loopback даже при регрессии.
    for key, value in (
        ("Kestrel__Endpoints__Injected__Url", "http://127.0.0.1:0"),
        ("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true"),
    ):
        failed = subprocess.run(
            [args.dotnet, str(assembly), "--urls", "http://127.0.0.1:0"], cwd=ROOT,
            env={**isolated_environment("InternalStand"), key: value}, capture_output=True,
            text=True, timeout=10, check=False,
        )
        assert failed.returncode != 0 and "alternative bindings and forwarding are disabled" in failed.stderr, key
        assert "Now listening on:" not in failed.stdout, key

    print("Kestrel HTTP: IPv4/IPv6, live OpenAPI 3.1, Problem Details, both routes reject Host/forwarding; "
          "alternative binding and forwarded override fail before listen; Production routes and booking HTTP writes absent.")


if __name__ == "__main__":
    main()
