"""Rerun a CI run's jobs that GitHub never gave a runner, until the run passes or a job really fails.

GitHub cancels a job that waits too long for a hosted runner. Rerunning such jobs keeps the results
of all the others. A job that ran and failed, or that somebody cancelled, stops this command.
It uses the caller's own gh sign-in, so the repository needs no token that may start workflows.
"""

import argparse
import json
import subprocess
import sys
import time


# The annotation GitHub leaves on the job. Without it, no runner and no steps can also mean that
# somebody cancelled the run or that another matrix job failed first.
UNASSIGNED = "was not acquired by Runner"
# Gate fails because of the job it waits for, so it never counts as a failure of its own.
GATE = "Gate"
MAXIMUM_ATTEMPTS = 12
POLL_SECONDS = 60


def unassigned(job, annotations):
    return (
        job["conclusion"] == "cancelled"
        and not job["runner_id"]
        and not job["steps"]
        and any(UNASSIGNED in annotation["message"] for annotation in annotations)
    )


def blockers(jobs, annotations):
    """The names of unsuccessful jobs that a rerun must not hide; annotations maps a job to its notes."""
    unsuccessful = [
        job for job in jobs if job["name"] != GATE and job["conclusion"] not in ("success", "skipped")
    ]
    if not unsuccessful:
        return ["no job without a runner explains the failed run"]
    return [job["name"] for job in unsuccessful if not unassigned(job, annotations(job))]


def api(path, *options):
    return json.loads(subprocess.check_output(["gh", "api", *options, f"repos/{{owner}}/{{repo}}/{path}"]))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("run", type=int, help="The CI run's ID.")
    run_id = parser.parse_args().run
    while True:
        run = api(f"actions/runs/{run_id}")
        if run["status"] != "completed":
            time.sleep(POLL_SECONDS)
            continue
        attempt = run["run_attempt"]
        if run["conclusion"] == "success":
            print(f"Run {run_id} passed at attempt {attempt}.")
            return
        # The latest attempt's list carries over the jobs that an earlier attempt finished.
        pages = api(f"actions/runs/{run_id}/jobs?per_page=100", "--paginate", "--slurp")
        found = blockers(
            [job for page in pages for job in page["jobs"]],
            lambda job: api(f"check-runs/{job['id']}/annotations"),
        )
        if found:
            sys.exit(f"Run {run_id} needs a person, attempt {attempt}: {'; '.join(found)}")
        if attempt >= MAXIMUM_ATTEMPTS:
            sys.exit(f"Run {run_id} still lacks a runner after {attempt} attempts.")
        print(f"Attempt {attempt} got no runner for some jobs; rerunning those.", flush=True)
        subprocess.run(["gh", "run", "rerun", str(run_id), "--failed"], check=True)
        # GitHub reports the finished attempt until it has started the new one.
        while api(f"actions/runs/{run_id}")["run_attempt"] == attempt:
            time.sleep(5)


if __name__ == "__main__":
    main()
