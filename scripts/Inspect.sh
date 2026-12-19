set -eu
read_disk
sectors=$(cat "$diskpath/size")
limits=$(gpt_field 40)
printf 'DISK|%s|%s|%s|%s|%s\n' "$disk" "$sectors" "$sector" "$guid" "$limits"
for path in "$diskpath"/*; do
    test -f "$path/partition" || continue
    name=$(sed -n 's/^PARTNAME=//p' "$path/uevent")
    uuid=$(sed -n 's/^PARTUUID=//p' "$path/uevent")
    number=$(cat "$path/partition")
    start=$(cat "$path/start")
    size=$(cat "$path/size")
    printf 'PART|%s|%s|%s|%s|%s|%s\n' "$name" "/dev/block/${path##*/}" "$number" "$start" "$size" "$uuid"
done
printf 'BT|%s\n' "$(settings get secure bluetooth_address 2>/dev/null || true)"
slot=$(getprop ro.boot.slot_suffix)
case "$slot" in _a|_b) ;; *) exit 1 ;; esac
for name in "uefi$slot" "boot$slot"; do
    read_partition "$name"
    printf 'BOOT|%s|%s|%s|%s\n' "$name" "$path" "$sectors" "$uuid"
done
