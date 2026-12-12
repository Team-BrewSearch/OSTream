#!/usr/bin/env bash
shopt -s nullglob

echo ""
echo "============================================"
echo "    OSTream - release publisher"
echo "============================================"

cd "$(dirname "$0")" || exit 1

SOLUTION="OSTream.slnx"
PROJECT="Frontend/OSTream.Frontend.csproj"
PUBLISH_DIR="publish"
RUNTIMES=("win-x86" "win-x64" "linux-x64" "linux-arm64")
ERROR_COUNT=0
SECONDS=0

SELECTED=()
PUBLISHED=()

ask_systems() {
    echo ""
    echo "Select systems to publish:"
    local i
    for i in "${!RUNTIMES[@]}"; do
        echo "  $((i + 1)). ${RUNTIMES[$i]}"
    done
    echo "Enter numbers (e.g. 1 3 or 1,3), or leave blank / enter 0 for all."
    local input norm tok s r idx dup ok
    local -a parts selected
    while true; do
        if ! read -r -p "Select: " input; then
            echo ""
            echo "[ERROR] No input (EOF)."
            exit 1
        fi
        if [[ -z "$input" || "$input" == "0" ]]; then
            SELECTED=("${RUNTIMES[@]}")
            return
        fi
        norm="${input//,/ }"
        parts=()
        for tok in $norm; do
            parts+=("$tok")
        done
        if [ ${#parts[@]} -eq 0 ]; then
            echo "[ERROR] No system numbers given."
            continue
        fi
        selected=()
        ok=1
        for tok in "${parts[@]}"; do
            if ! [[ "$tok" =~ ^(0|[1-9][0-9]*)$ ]]; then
                echo "[ERROR] Invalid entry: '$tok'"
                ok=0
                break
            fi
            idx=$((tok - 1))
            if (( idx < 0 || idx >= ${#RUNTIMES[@]} )); then
                echo "[ERROR] Unknown system number: $tok"
                ok=0
                break
            fi
            r="${RUNTIMES[$idx]}"
            dup=0
            for s in "${selected[@]}"; do
                if [[ "$s" == "$r" ]]; then dup=1; break; fi
            done
            if (( dup == 0 )); then
                selected+=("$r")
            fi
        done
        if (( ok )); then
            if [ ${#selected[@]} -eq 0 ]; then
                echo "[ERROR] No systems selected."
                continue
            fi
            SELECTED=("${selected[@]}")
            return
        fi
    done
}

publish_runtime() {
    local RUNTIME="$1"
    local SELF_CONTAINED="true"
    local OUTPUT="$PUBLISH_DIR/$RUNTIME"
    echo ""
    echo "============================================"
    echo "   Publishing $RUNTIME  (self-contained: $SELF_CONTAINED)"
    echo "============================================"
    local PROPS=(-p:PublishSingleFile=true -p:PublishTrimmed=false -p:DebugType=none -p:DebugSymbols=false)
    if [ "$SELF_CONTAINED" = "true" ]; then
        PROPS+=(-p:PublishTrimmed=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true)
    fi
    if dotnet publish "$PROJECT" -c Release -r "$RUNTIME" \
        --self-contained "$SELF_CONTAINED" \
        "${PROPS[@]}" \
        -o "$OUTPUT" \
        --nologo \
        --verbosity minimal; then
        echo "[SUCCESS] $RUNTIME -> $OUTPUT"
        PUBLISHED+=("$RUNTIME")
        return 0
    fi
    echo "[ERROR] $RUNTIME failed."
    ERROR_COUNT=$((ERROR_COUNT + 1))
    return 1
}

verify_archive() {
    local OUT="$1"
    shift
    local expected=("$@")
    local tmp
    tmp="$(mktemp -d)" || return 1
    if ! "$SEVENZ" x -y -o"$tmp" "$OUT" > /dev/null 2>&1; then
        rm -rf "$tmp"
        return 1
    fi
    local actual exp_sorted
    actual="$(cd "$tmp" && find . -maxdepth 1 -type f -printf '%f\n' | sort)"
    exp_sorted="$(printf '%s\n' "${expected[@]}" | sort)"
    if [ "$actual" != "$exp_sorted" ]; then
        echo "[ERROR] $OUT content mismatch"
        echo "expected files:"
        echo "$exp_sorted"
        echo "actual files:"
        echo "$actual"
        rm -rf "$tmp"
        return 1
    fi
    rm -rf "$tmp"
    return 0
}

find_7z() {
    local cand
    for cand in 7z 7za; do
        if command -v "$cand" >/dev/null 2>&1; then
            command -v "$cand"
            return 0
        fi
    done
    return 1
}

package_runtime() {
    local RUNTIME="$1"
    local SRC="$PUBLISH_DIR/$RUNTIME"
    local OUT="$PUBLISH_DIR/$RUNTIME.7z"
    if [ ! -d "$SRC" ]; then
        echo "[ERROR] $RUNTIME: output folder not found: $SRC"
        ERROR_COUNT=$((ERROR_COUNT + 1))
        return 1
    fi
    local -a FILES=()
    local f
    for f in "$SRC"/*; do
        [ -f "$f" ] || continue
        FILES+=("$f")
    done
    if [ ${#FILES[@]} -eq 0 ]; then
        echo "[ERROR] $RUNTIME: no files to package in $SRC"
        ERROR_COUNT=$((ERROR_COUNT + 1))
        return 1
    fi
    local -a NAMES=()
    for f in "${FILES[@]}"; do
        NAMES+=("$(basename "$f")")
    done
    echo ""
    echo "============================================"
    echo "   Packaging $RUNTIME -> $OUT"
    echo "============================================"
    local OUT_ABS="$PWD/$OUT"
    if ( cd "$SRC" && "$SEVENZ" a -t7z -mx=9 "$OUT_ABS" "${NAMES[@]}" ); then
        echo "[SUCCESS] $RUNTIME -> $OUT"
    else
        echo "[ERROR] Failed to create $OUT"
        ERROR_COUNT=$((ERROR_COUNT + 1))
        return 1
    fi
    if "$SEVENZ" t "$OUT" > /dev/null 2>&1; then
        echo "[OK] $OUT integrity verified"
    else
        echo "[ERROR] $OUT failed integrity test"
        ERROR_COUNT=$((ERROR_COUNT + 1))
        return 1
    fi
    if ! verify_archive "$OUT" "${NAMES[@]}"; then
        echo "[ERROR] $OUT verification failed"
        ERROR_COUNT=$((ERROR_COUNT + 1))
        return 1
    fi
    echo "[OK] $OUT contents verified"
    rm -rf "$SRC"
    echo "[INFO] Removed $SRC"
}

ask_systems

if [ -d "$PUBLISH_DIR" ]; then
    echo "[INFO] Cleaning previous publish output..."
    rm -rf "$PUBLISH_DIR"
fi

echo "[INFO] Building all projects in Release..."
if dotnet build "$SOLUTION" -c Release --nologo --verbosity minimal; then
    for RUNTIME in "${SELECTED[@]}"; do
        publish_runtime "$RUNTIME"
    done
else
    echo ""
    echo "[ERROR] Release build failed. Nothing was published."
    ERROR_COUNT=$((ERROR_COUNT + 1))
fi

SEVENZ="${SEVENZ_CMD:-}"
if [ -z "$SEVENZ" ]; then
    if SEVENZ="$(find_7z)"; then
        echo "[INFO] Using 7-Zip: $SEVENZ"
    else
        echo "[ERROR] 7-Zip not found (7z/7za). Install 7-Zip or set SEVENZ_CMD."
        ERROR_COUNT=$((ERROR_COUNT + 1))
    fi
fi

if [ -n "$SEVENZ" ]; then
    for RUNTIME in "${PUBLISHED[@]}"; do
        package_runtime "$RUNTIME"
    done
fi

echo ""
echo "============================================"
if [ "$ERROR_COUNT" -eq 0 ]; then
    echo "   PUBLISH COMPLETED SUCCESSFULLY"
else
    echo "   PUBLISH COMPLETED WITH ERRORS"
    echo "   Failed targets: $ERROR_COUNT"
fi
echo "============================================"
echo ""
echo "Output archives:"
FOUND=0
for f in "$PUBLISH_DIR"/*.7z; do
    echo "  $(basename "$f")  $(wc -c < "$f" | tr -d ' ') bytes"
    FOUND=1
done
if [ "$FOUND" -eq 0 ]; then
    echo "  (none)"
fi
echo ""
ELAPSED_MM=$(( SECONDS / 60 ))
ELAPSED_SS=$(( SECONDS % 60 ))
echo "[INFO] Elapsed: ${ELAPSED_MM}m ${ELAPSED_SS}s"
exit "$ERROR_COUNT"
