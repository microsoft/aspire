import os
import re
import sys


MAX_RUNNERS_PER_OS = 256
MAX_MATRIX_JOBS = 256


def main():
    runners_per_os = os.environ["RUNNERS_PER_OS"]
    target_oses = os.environ["TARGET_OSES"]

    if not re.fullmatch(r"[1-9][0-9]*", runners_per_os):
        print("::error::RUNNERS_PER_OS must be a positive integer.")
        return 1

    selected_os_count = len(target_oses.split(","))
    if len(runners_per_os) > len(str(MAX_RUNNERS_PER_OS)):
        print(f"::error::RUNNERS_PER_OS must not exceed {MAX_RUNNERS_PER_OS}.")
        return 1

    runner_count = int(runners_per_os)
    if runner_count > MAX_RUNNERS_PER_OS:
        print(f"::error::RUNNERS_PER_OS must not exceed {MAX_RUNNERS_PER_OS}.")
        return 1

    if runner_count * selected_os_count > MAX_MATRIX_JOBS:
        print(f"::error::The runner matrix cannot contain more than {MAX_MATRIX_JOBS} jobs.")
        return 1

    return 0


if __name__ == "__main__":
    sys.exit(main())
