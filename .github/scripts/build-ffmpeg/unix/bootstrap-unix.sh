#!/usr/bin/env bash

# Runs the Unix ffmpeg build (Tools/FFmpeg/build-ffmpeg.sh, the script users build with) into $FFMPEG_OUTPUT_DIR, with retries. The build downloads sources
# from several third-party servers that are occasionally unavailable, so a transient failure (e.g. a download link being temporarily down) should not fail
# the whole CI run on the first try. build-ffmpeg.sh deletes the work directory an earlier attempt left behind, so each retry starts from a clean slate.

# Exit on unset variable or failed pipe (but not on command failure, which is handled per attempt).
set -uo pipefail

# Get directory of this script.
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
build_script="$script_dir/../../../../Tools/FFmpeg/build-ffmpeg.sh"

# Fail early if the workflow did not provide the output directory.
: "${FFMPEG_OUTPUT_DIR:?FFMPEG_OUTPUT_DIR must be set by the workflow}"

# The build script downloads each source with a bare curl call, three times before it gives up. A curl config file that only this build sees makes each
# of those calls retry a timeout or a refused connection a few times, and gives it the limits that it lacks: without a connect timeout a server that does
# not answer holds a call for the system's two minutes per try, which cost a run over an hour per unreachable server and its whole time limit for two.
# With these a server that does not answer costs about two minutes a call, and a transfer that stalls is given up after a minute. Options on curl's
# command line still take precedence, so the build script's release lookup at ffmpeg.org keeps its own timeouts and retries.
curl_home="$(mktemp -d)"
printf '%s\n' 'connect-timeout = 20' 'speed-limit = 1024' 'speed-time = 60' 'retry = 3' 'retry-delay = 10' 'retry-connrefused' > "$curl_home/.curlrc"
export CURL_HOME="$curl_home"

# Total number of attempts (1 initial + 2 retries).
max_attempts=3

for (( attempt = 1; attempt <= max_attempts; attempt++ )); do
  echo "ffmpeg build attempt $attempt of $max_attempts..."

  # Capture the exit code of the build without aborting this loop on failure.
  status=0
  bash "$build_script" --install-prerequisites "$FFMPEG_OUTPUT_DIR" || status=$?

  if (( status == 0 )); then
    echo "ffmpeg build succeeded on attempt $attempt."
    exit 0
  fi

  if (( attempt >= max_attempts )); then
    echo "ffmpeg build failed after $max_attempts attempts (exit code $status)." >&2
    exit "$status"
  fi

  echo "ffmpeg build failed on attempt $attempt (exit code $status); retrying..." >&2
done
