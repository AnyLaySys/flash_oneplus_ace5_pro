set -eu
directory=$1
serial=$2
slot=$3
version=$4
disk_guid=$5
boot_path=$6
boot_size=$7
boot_guid=$8
assert_device
read_disk
test "$guid" = "$disk_guid"
umask 077
for tool in dd cmp blockdev sha256sum stat readlink tar find cp chmod chown; do
    command -v "$tool" >/dev/null
done
mkdir -p "$directory/ro/efs" "$directory/ro/pfm/licenses"
partitions="modemst1 modemst2 fsg fsc oplusstanvbk oplusdycnvbk"
modem_block() {
    source=$1
    test "$1" != oplusstanvbk || source="${1}_$slot"
    read_partition "$source"
}
for name in $partitions; do
    modem_block "$name"
    size=$(blockdev --getsize64 "$path")
    test "$size" -gt 0
    test "$size" -le 67108864
    target="$directory/ro/efs/$name"
    stable=false
    for attempt in 1 2 3; do
        dd if="$path" of="$target" bs=1048576 2>/dev/null
        test "$(stat -c %s "$target")" = "$size"
        if cmp -s "$target" "$path"; then stable=true; break; fi
    done
    if test "$stable" != true; then echo "EFS changed while reading: $name" >&2; exit 1; fi
done
for root in /vendor /odm /mnt/vendor/persist; do
    if test -d "$root"; then find "$root" -type f -name '*.pfm'; fi
done > "$directory/licenses.list"
while IFS= read -r source; do
    name=${source##*/}
    case "$name" in *[!A-Za-z0-9_.-]*|.*) exit 1 ;; esac
    target="$directory/ro/pfm/licenses/$name"
    if test -f "$target"; then cmp -s "$source" "$target"; else cp "$source" "$target"; fi
done < "$directory/licenses.list"
count=0
cd "$directory/ro"
for file in efs/* pfm/licenses/*.pfm; do
    test -f "$file"
    test -s "$file"
    count=$((count + 1))
    test "$count" -le 38
    size=$(stat -c %s "$file")
    hash=$(sha256sum "$file")
    printf 'FILE|%s|%s|%s\n' "$file" "$size" "${hash%% *}"
done
test "$count" -gt 6
for name in $partitions; do
    modem_block "$name"
    if ! cmp -s "efs/$name" "$path"; then
        echo "EFS changed during capture; retry device check" >&2
        exit 1
    fi
done
tar -cf "$directory/modem.tar" efs/* pfm/licenses/*.pfm
check_boot() {
    assert_device
    assert_target "boot_$slot" "$boot_path" "$boot_size" "$boot_guid"
}
check_boot
boot_image="$directory/android-boot.img"
dd if="$boot_path" of="$boot_image" bs=1048576 2>/dev/null
test "$(stat -c %s "$boot_image")" -eq "$boot_size"
cmp -s "$boot_image" "$boot_path"
check_boot
boot_hash=$(sha256sum "$boot_image")
chown 2000:2000 "$directory/modem.tar" "$boot_image"
chmod 600 "$directory/modem.tar" "$boot_image"
printf 'BOOT_CAPTURE|%s\n' "${boot_hash%% *}"
printf 'BT|%s\n' "$(settings get secure bluetooth_address 2>/dev/null || true)"
printf 'MODEM_CAPTURE_OK\n'
