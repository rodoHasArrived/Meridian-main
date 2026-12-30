"""Compare real dated-price layouts inside a disposable, network-isolated PostgreSQL."""
from pathlib import Path
import subprocess
import time

HERE = Path(__file__).resolve().parent
MIGRATIONS = HERE.parents[1] / "src/Meridian.Storage/SecurityMaster/Migrations"


def run(*args, **kwargs):
    return subprocess.run(["docker", *args], check=True, text=True, **kwargs)


def main():
    scripts = []
    for number in ("022", "034", "065", "084"):
        path, = MIGRATIONS.glob(f"{number}_*.sql")
        scripts.append(path.read_text().replace("__SCHEMA__", "prices"))
    sql = (HERE / "price_layout.sql").read_text().replace("-- @migrations", "\n".join(scripts))
    container = run("run", "--rm", "-d", "--network", "none", "-e",
                    "POSTGRES_HOST_AUTH_METHOD=trust", "postgres:16.14-alpine",
                    capture_output=True).stdout.strip()
    try:
        for _ in range(60):
            try:
                run("exec", container, "pg_isready", "-h", "127.0.0.1",
                    "-U", "postgres", capture_output=True)
                break
            except subprocess.CalledProcessError:
                time.sleep(1)
        else:
            raise RuntimeError("Disposable PostgreSQL failed to start")
        run("exec", "-i", container, "psql", "-X", "-q", "-U", "postgres",
            "-v", "ON_ERROR_STOP=1", input=sql)
    finally:
        run("rm", "-f", container, capture_output=True)


if __name__ == "__main__":
    main()
