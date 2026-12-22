#!/bin/bash

# Mostra em qual etapa a conexão com a GOG falhou e por quê.
# Uso: gog-doctor
# Testar um código de outro servidor: gog-doctor --join CODIGO
set -uo pipefail

AUTH_FILE=/gog-auth/auth.json
COMET_LOG=/tmp/comet/comet.log
PROBE_OUT="$(mktemp)"
trap 'rm -f "${PROBE_OUT}"' EXIT
fails=0

ok()   { printf '  \e[32m[ OK ]\e[0m %s\n' "$1"; }
bad()  { printf '  \e[31m[FALHA]\e[0m %s\n         -> %s\n' "$1" "$2"; fails=$((fails + 1)); }
note() { printf '  \e[33m[AVISO]\e[0m %s\n' "$1"; }
finish() {
    echo
    if [ "${fails}" -eq 0 ]; then echo "Resultado: a conexão com a GOG está funcionando."; else echo "Resultado: ${fails} falha(s). Corrija a primeira da lista e rode de novo."; fi
    exit "$((fails > 0))"
}

echo "1. Credencial da GOG"
if [ ! -e "${AUTH_FILE}" ]; then
    bad "auth.json não está na pasta gog-auth" "Entre na GOG pelo Heroic e copie ~/.config/heroic/gog_store/auth.json (no Windows: %APPDATA%\\heroic\\gog_store\\auth.json)."
    finish
elif ! grep -q '"refresh_token"' "${AUTH_FILE}" 2>/dev/null; then
    bad "auth.json vazio, ilegível ou sem login" "Copie o arquivo de novo depois de entrar na GOG pelo Heroic. No Linux, confira USER_ID no .env."
    finish
fi
ok "auth.json encontrado"

echo "2. Internet"
if ! getent ahostsv4 auth.gog.com > /dev/null; then
    bad "o contêiner não resolve auth.gog.com" "DNS ou internet fora do ar. Se o computador navega normalmente, adicione dns: [1.1.1.1] ao serviço server."
    finish
fi
ok "DNS"
for host in auth.gog.com gameplay.gog.com notifications-pusher.gog.com; do
    if curl -s -o /dev/null --max-time 10 "https://${host}/"; then ok "HTTPS ${host}"; else bad "sem conexão HTTPS com ${host}" "Firewall, proxy ou GOG fora do ar."; fi
done

echo "3. Comet (serviço que faz o papel do GOG Galaxy)"
if ! nc -z 127.0.0.1 9977 2>/dev/null; then
    bad "o Comet não está respondendo" "$(tail -n 3 "${COMET_LOG}" 2>/dev/null | tr '\n' ' ')"
    finish
fi
ok "respondendo na porta 9977"

echo "4. Login, sala e código de convite (SDK real da GOG, sala de teste)"
export GAME_DIR=/data/game LD_LIBRARY_PATH=/data/game
if [ "${1:-}" = "--join" ]; then
    timeout 120 /opt/gog-probe/gog-probe join "${2:?informe o código}" --seconds 20 > "${PROBE_OUT}" 2>&1
else
    timeout 120 /opt/gog-probe/gog-probe host --seconds 3 > "${PROBE_OUT}" 2>&1
fi
if ! grep -q 'STAGE logged-on OK' "${PROBE_OUT}"; then
    if tail -n 60 "${COMET_LOG}" 2>/dev/null | grep -q 'Status(40[0-9]'; then
        bad "a GOG recusou o login guardado em auth.json" "O login expirou ou foi encerrado. Entre de novo na GOG pelo Heroic, copie o auth.json e reinicie o servidor."
    elif grep -q 'NO_LICENSE' "${PROBE_OUT}"; then
        bad "esta conta GOG não tem Stardew Valley" "Use o auth.json de uma conta que comprou o jogo."
    else
        bad "o login na GOG não completou" "$(grep -E 'FAILED|TIMEOUT|exception' "${PROBE_OUT}" | tail -n 1)"
    fi
    finish
fi
ok "login na GOG"
if grep -q 'LOBBY_IS_FULL' "${PROBE_OUT}"; then
    bad "a sala recusou a entrada como cheia" "Quase sempre é a mesma conta GOG do servidor tentando entrar nele. O jogador precisa de outra conta."
    finish
fi
if grep -qE 'STAGE (lobby|join) OK' "${PROBE_OUT}"; then ok "sala e código de convite"; else bad "a GOG não abriu a sala" "$(grep -E 'FAILED|TIMEOUT' "${PROBE_OUT}" | tail -n 1)"; finish; fi
if [ "${1:-}" = "--join" ]; then
    if grep -q 'STAGE p2p OK' "${PROBE_OUT}"; then ok "dados trafegando com o servidor: $(sed -n 's/.*STAGE p2p OK //p' "${PROBE_OUT}")"; else bad "entrou na sala, mas nenhum dado chegou" "A rede bloqueia UDP entre os dois lados."; fi
fi

echo "5. Rede para os jogadores"
nat="$(sed -n 's/.*STAGE nat NAT_TYPE_//p' "${PROBE_OUT}" | head -n 1)"
case "${nat}" in
    FULL_CONE|ADDRESS_RESTRICTED) ok "NAT ${nat}: conexão direta deve funcionar" ;;
    "") note "tipo de NAT não detectado" ;;
    *) note "NAT ${nat}: conexões podem depender do repasse (relay) da GOG. No Linux, use docker-compose.gog-linux.yml." ;;
esac

echo "6. Servidor"
status="$(curl -fsS --max-time 3 ${API_KEY:+-H "Authorization: Bearer ${API_KEY}"} "http://127.0.0.1:${API_PORT:-8080}/status" 2>/dev/null || true)"
code="$(printf '%s' "${status}" | grep -oE '"inviteCode": ?"[^"]+"' | cut -d'"' -f4)"
if [ -n "${code}" ]; then ok "código de convite atual: ${code}"; else note "a fazenda ainda não tem código (o jogo pode estar carregando). Resposta: ${status:-sem resposta}"; fi
echo "         A conta GOG do servidor não consegue entrar nele: cada jogador precisa da própria conta."
finish
