"""Run the calendar inbox on a local production build with synthetic browser responses only."""
import argparse
import secrets
import subprocess

from run_local_club import HOST, ROOT, clean_environment, port, web_server


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--browser", choices=("chrome", "firefox", "edge"))
    browser = parser.parse_args().browser
    args = ["node", "tests/club-web/inbox.cjs"]
    if browser:
        args += ["--browser", browser]
    base = clean_environment()
    server = base.copy()
    server.pop("NODE_PATH", None)
    web = port()
    url = f"http://{HOST}:{web}/club"
    with web_server(server, "demo", False, secrets.token_hex(32), port(), web, url):
        subprocess.run(args, cwd=ROOT, env=dict(base, CLUB_TEST_PORT=str(web)), check=True)


if __name__ == "__main__":
    main()
