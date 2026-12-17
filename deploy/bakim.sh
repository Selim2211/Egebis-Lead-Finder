#!/usr/bin/env bash
# Egebis Lead Finder - sunucu bakim ve izleme betigi
#
# Iki kullanim:
#   bakim.sh izle   -> 5 dakikada bir (cron). Uygulama yanit veriyor mu, sunucu yuku/disk/bellek nasil?
#                      Sunucu sikisiksa o anda en cok islemci/bellek kullanan programlari kaydeder
#                      (yavasligin hangi programdan geldigini sonradan gormek icin). Uygulama ust uste
#                      yanit vermezse yeniden baslatir.
#   bakim.sh gunluk -> Gecede bir (cron). Veritabani yedegi (son 14 gun), veritabani bakimi
#                      (VACUUM ANALYZE), kullanilmayan Docker imaj/derleme artiklarinin temizligi,
#                      disk raporu.
#
# Kurulum (sunucuda, root olarak):
#   sudo install -m 750 deploy/bakim.sh /usr/local/bin/egebis-bakim
#   sudo crontab -e   ve su iki satiri ekleyin:
#     */5 * * * * /usr/local/bin/egebis-bakim izle   >/dev/null 2>&1
#     30 3 * * *  /usr/local/bin/egebis-bakim gunluk >/dev/null 2>&1
#
# Kayitlar: /var/log/egebis/izleme.log ve /var/log/egebis/bakim.log
# Yedekler: /var/backups/egebis/egebis-YYYYMMDD-HHMM.dump
#
# GUVENLIK: Docker volume'leri (pgdata, appkeys) ve calisan/duran konteynerler SILINMEZ.
# Yalnizca hicbir konteynerin kullanmadigi "sahipsiz" imajlar ve 7 gunden eski derleme onbellegi silinir.
# Sifre kullanilmaz: yedek, veritabani konteynerinin kendi ortam degiskenleriyle alinir.

set -u

APP_CONTAINER="${APP_CONTAINER:-egebis-app}"
DB_CONTAINER="${DB_CONTAINER:-egebis-db}"
APP_URL="${APP_URL:-http://localhost:8091/health}"
LOG_DIR="${LOG_DIR:-/var/log/egebis}"
BACKUP_DIR="${BACKUP_DIR:-/var/backups/egebis}"
BACKUP_KEEP_DAYS="${BACKUP_KEEP_DAYS:-14}"
DISK_WARN_PERCENT="${DISK_WARN_PERCENT:-90}"
SLOW_MS="${SLOW_MS:-3000}"
STATE_DIR="${STATE_DIR:-/var/lib/egebis-bakim}"

mkdir -p "$LOG_DIR" "$BACKUP_DIR" "$STATE_DIR"
chmod 700 "$BACKUP_DIR"

now() { date '+%Y-%m-%d %H:%M:%S'; }

# Kayit dosyasi 5 MB'i asarsa bir eskisi saklanip yenisine gecilir (log diski doldurmasin).
rotate() {
    local f="$1"
    if [ -f "$f" ] && [ "$(stat -c %s "$f")" -gt 5242880 ]; then
        mv -f "$f" "$f.1"
    fi
}

disk_percent() { df -P "${1:-/}" | awk 'NR==2 {gsub("%","",$5); print $5}'; }

docker_root() { docker info --format '{{.DockerRootDir}}' 2>/dev/null || echo /var/lib/docker; }

# ---------------------------------------------------------------- izle (5 dk)
izle() {
    local log="$LOG_DIR/izleme.log"
    rotate "$log"

    local cpus load1 mem_avail swap_used disk code ms
    cpus=$(nproc)
    load1=$(awk '{print $1}' /proc/loadavg)
    mem_avail=$(awk '/MemAvailable/ {printf "%d", $2/1024}' /proc/meminfo)
    swap_used=$(awk '/SwapTotal/ {t=$2} /SwapFree/ {f=$2} END {printf "%d", (t-f)/1024}' /proc/meminfo)
    disk=$(disk_percent "$(docker_root)")

    # Uygulama yanit suresi (sunucunun kendisinden, ag haric).
    local start end
    start=$(date +%s%3N)
    code=$(curl -s -o /dev/null -w '%{http_code}' --max-time 30 "$APP_URL" || echo 000)
    end=$(date +%s%3N)
    ms=$((end - start))

    local busy=0
    awk -v l="$load1" -v c="$cpus" 'BEGIN {exit !(l > c)}' && busy=1
    [ "$ms" -gt "$SLOW_MS" ] && busy=1
    [ "$code" != "200" ] && busy=1

    echo "$(now) yanit=${code} ${ms}ms  yuk=${load1}/${cpus}cpu  bos_bellek=${mem_avail}MB  swap=${swap_used}MB  disk=%${disk}" >> "$log"

    if [ "$busy" -eq 1 ]; then
        {
            echo "  -- sunucu sikisik: en cok ISLEMCI kullanan 10 program --"
            ps -eo pid,user,%cpu,%mem,etime,comm --sort=-%cpu | head -n 11 | sed 's/^/  /'
            echo "  -- en cok BELLEK kullanan 5 program --"
            ps -eo pid,user,%mem,rss,comm --sort=-rss | head -n 6 | sed 's/^/  /'
            echo "  -- konteynerler --"
            docker stats --no-stream --format '  {{.Name}}  cpu={{.CPUPerc}}  bellek={{.MemUsage}}' 2>/dev/null
        } >> "$log"
    fi

    if [ "$disk" -ge "$DISK_WARN_PERCENT" ]; then
        echo "$(now) UYARI: disk %${disk} dolu. Dolarsa uygulama ve veritabani durur." >> "$log"
    fi

    # Uygulama 3 kez ust uste (15 dk) yanit vermezse yeniden baslatilir.
    local fails_file="$STATE_DIR/fails" fails=0
    [ -f "$fails_file" ] && fails=$(cat "$fails_file")
    if [ "$code" = "200" ]; then
        echo 0 > "$fails_file"
    else
        fails=$((fails + 1))
        echo "$fails" > "$fails_file"
        if [ "$fails" -ge 3 ]; then
            echo "$(now) Uygulama 15 dakikadir yanit vermiyor: $APP_CONTAINER yeniden baslatiliyor." >> "$log"
            docker restart "$APP_CONTAINER" >> "$log" 2>&1
            echo 0 > "$fails_file"
        fi
    fi
}

# ---------------------------------------------------------------- gunluk (gece)
gunluk() {
    local log="$LOG_DIR/bakim.log"
    rotate "$log"
    exec >> "$log" 2>&1
    echo "==== $(now) gunluk bakim ===="

    # 1) Veritabani yedegi. Diskte yer yoksa yedek alinmaz (diski tamamen doldurmamak icin).
    local backup_disk
    backup_disk=$(disk_percent "$BACKUP_DIR")
    if [ "$backup_disk" -lt 98 ]; then
        local file="$BACKUP_DIR/egebis-$(date +%Y%m%d-%H%M).dump"
        if docker exec "$DB_CONTAINER" sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc' > "$file.tmp" \
            && [ -s "$file.tmp" ]; then
            mv "$file.tmp" "$file"
            chmod 600 "$file"
            echo "Yedek alindi: $file ($(du -h "$file" | cut -f1))"
        else
            rm -f "$file.tmp"
            echo "HATA: veritabani yedegi alinamadi."
        fi
        find "$BACKUP_DIR" -name 'egebis-*.dump' -mtime +"$BACKUP_KEEP_DAYS" -delete
    else
        echo "UYARI: disk %${backup_disk} dolu, yedek atlandi."
    fi
    echo "Not: sifreli alanlar icin appkeys volume'undaki anahtar da yedeklenmeli (bkz. docker-compose.yml)."

    # 2) Veritabani bakimi: silinen satirlarin yeri geri kazanilir, sorgu istatistikleri tazelenir.
    if docker exec "$DB_CONTAINER" sh -c 'psql -q -U "$POSTGRES_USER" -d "$POSTGRES_DB" -c "VACUUM (ANALYZE);"'; then
        echo "Veritabani bakimi (VACUUM ANALYZE) tamam."
    else
        echo "HATA: veritabani bakimi yapilamadi."
    fi

    # 3) Docker artiklari: yalnizca hicbir konteynerin kullanmadigi etiketsiz imajlar ve
    #    7 gunden eski derleme onbellegi. Volume, konteyner ve etiketli imaja dokunulmaz.
    docker image prune -f
    docker builder prune -f --filter until=168h

    # 4) Rapor.
    echo "Disk (Docker klasoru): %$(disk_percent "$(docker_root)")"
    df -h -x tmpfs -x devtmpfs -x overlay 2>/dev/null
    echo "Docker kullanimi:"
    docker system df
    echo "Diskte en cok yer kaplayan klasorler (/var):"
    du -xh --max-depth=1 /var 2>/dev/null | sort -rh | head -n 8
    echo
}

case "${1:-}" in
    izle) izle ;;
    gunluk) gunluk ;;
    *) echo "Kullanim: $0 izle|gunluk"; exit 2 ;;
esac
