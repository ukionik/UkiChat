<script setup lang="ts">
import type { TwitchAuthStatus } from '~/types/TwitchAuth'
import type { DonationAlertsAuthStatus } from '~/types/DonationAlertsAuth'
import { useSignalR } from '~/composables/useSignalR'
import MenuSettingsItem from '~/components/MenuSettingsItem.vue'
import GeneralSettings from '~/components/settings/GeneralSettings.vue'
import AppearanceSettings from '~/components/settings/AppearanceSettings.vue'
import PlatformSettings from '~/components/settings/PlatformSettings.vue'
import IntegrationsSettings from '~/components/settings/IntegrationsSettings.vue'

const { startSignalR, invokeGet, invokeUpdate, on, onConnected } = useSignalR()
const { getLanguage } = useLocalization()
const { t } = useI18n()
const { mainWindowScale, overlayScale } = useScaleSettings()
const { mainWindowTheme, overlayTheme } = useThemeSettings()
const { mainWindowMessageHideDelay, overlayMessageHideDelay } = useMessageHideSettings()
const { overlayHideClippedMessages } = useClipSettings()
const { overlayHideSystemMessages } = useSystemMessageSettings()
const { mentionNicknames } = useMentionSettings()

const appSettingsInfo = ref({ profileName: '', language: 'en' })
const activeRoot = ref('general')
const currentLanguage = ref('ru')

const languages = [
  { code: 'ru', flag: '🇷🇺', label: 'Русский' },
  { code: 'en', flag: '🇬🇧', label: 'English' },
]

function selectRoot(key: string) {
  activeRoot.value = key
}

async function changeLanguage(lang: string) {
  if (currentLanguage.value === lang) return
  await getLanguage(lang)
  currentLanguage.value = lang
}

const state = reactive({
  settings: {
    twitch: { channel: '', showStreamUptime: false },
    vkVideoLive: { channel: '' },
    youTube: { channel: '' }
  }
})

const twitchAuth = ref<TwitchAuthStatus>({ authorized: false, login: null })
const donationAlertsAuth = ref<DonationAlertsAuthStatus>({ authorized: false, name: null })

// Локальную копию канала обязательно держим в актуальном виде: updateTwitchShowStreamUptime
// шлёт канал вместе с флагом, а UpdateTwitchSettings на бэкенде перезаписывает им поле в БД.
// Пока копия обновлялась только в loadState, галочка "время эфира" откатывала канал на тот,
// что был при открытии настроек — на первом запуске пустой, то есть просто стирала его.
async function changeTwitchChannel(channel: string) {
  state.settings.twitch.channel = channel
  await invokeUpdate('ChangeTwitchChannel', channel)
}

async function updateTwitchShowStreamUptime(showStreamUptime: boolean) {
  state.settings.twitch.showStreamUptime = showStreamUptime
  await invokeUpdate('UpdateTwitchSettings', {
    channel: state.settings.twitch.channel,
    showStreamUptime
  })
}

async function changeVkVideoLiveChannel(channel: string) {
  state.settings.vkVideoLive.channel = channel
  await invokeUpdate('ChangeVkVideoLiveChannel', channel)
}

async function changeYouTubeChannel(channel: string) {
  state.settings.youTube.channel = channel
  await invokeUpdate('ChangeYouTubeChannel', channel)
}

async function authorizeTwitch() {
  await invokeUpdate('StartTwitchAuth')
}

async function logoutTwitch() {
  await invokeUpdate('LogoutTwitch')
}

async function authorizeDonationAlerts() {
  await invokeUpdate('StartDonationAlertsAuth')
}

async function logoutDonationAlerts() {
  await invokeUpdate('LogoutDonationAlerts')
}

// Рассылаем пачку случайных тестовых сообщений в реальные окна (index/chat)
// через тот же канал, что и настоящий чат (хаб SendChatMessage → OnChatMessage).
// Растягиваем во времени, чтобы выглядело как живой чат.
let testSendTimers: ReturnType<typeof setTimeout>[] = []
function sendTestMessages() {
  const count = 12
  const intervalMs = 650
  for (let i = 0; i < count; i++) {
    const timer = setTimeout(() => {
      invokeUpdate('SendChatMessage', createSampleMessage())
    }, i * intervalMs)
    testSendTimers.push(timer)
  }
}

onBeforeUnmount(() => {
  testSendTimers.forEach(clearTimeout)
  testSendTimers = []
})

let scaleSettingsLoaded = false
let themeSettingsLoaded = false

watch(mainWindowScale, (val) => {
  if (!scaleSettingsLoaded) return
  invokeUpdate('BroadcastScaleSettings', val, overlayScale.value)
})

watch(overlayScale, (val) => {
  if (!scaleSettingsLoaded) return
  invokeUpdate('BroadcastScaleSettings', mainWindowScale.value, val)
})

watch(mainWindowTheme, (val) => {
  if (!themeSettingsLoaded) return
  invokeUpdate('BroadcastThemeSettings', val, overlayTheme.value)
})

watch(overlayTheme, (val) => {
  if (!themeSettingsLoaded) return
  invokeUpdate('BroadcastThemeSettings', mainWindowTheme.value, val)
})

let messageHideSettingsLoaded = false

watch(mainWindowMessageHideDelay, (val) => {
  if (!messageHideSettingsLoaded) return
  invokeUpdate('BroadcastMessageHideSettings', val, overlayMessageHideDelay.value)
})

watch(overlayMessageHideDelay, (val) => {
  if (!messageHideSettingsLoaded) return
  invokeUpdate('BroadcastMessageHideSettings', mainWindowMessageHideDelay.value, val)
})

let clipSettingsLoaded = false

watch(overlayHideClippedMessages, (val) => {
  if (!clipSettingsLoaded) return
  invokeUpdate('BroadcastClipSettings', val)
})

let systemMessageSettingsLoaded = false

watch(overlayHideSystemMessages, (val) => {
  if (!systemMessageSettingsLoaded) return
  invokeUpdate('BroadcastSystemMessageSettings', val)
})

let mentionSettingsLoaded = false

watch(mentionNicknames, (val) => {
  if (!mentionSettingsLoaded) return
  invokeUpdate('BroadcastMentionSettings', val)
}, { deep: true })

// Загрузка состояния с бэкенда. Вызывается при каждом (пере)подключении,
// чтобы после перезапуска приложения окно настроек показывало актуальные значения.
async function loadState() {
  // На время загрузки глушим watch'и, иначе прочитанные значения уедут обратно на бэкенд.
  scaleSettingsLoaded = false
  themeSettingsLoaded = false
  messageHideSettingsLoaded = false
  clipSettingsLoaded = false
  systemMessageSettingsLoaded = false
  mentionSettingsLoaded = false

  try {
    appSettingsInfo.value = await invokeGet('GetActiveAppSettingsInfo')
    currentLanguage.value = appSettingsInfo.value.language
    await getLanguage(appSettingsInfo.value.language)
    state.settings = await invokeGet('GetActiveAppSettingsData')

    twitchAuth.value = await invokeGet('GetTwitchAuthStatus')
    donationAlertsAuth.value = await invokeGet('GetDonationAlertsAuthStatus')

    const scaleSettings = await invokeGet('GetScaleSettings')
    mainWindowScale.value = scaleSettings.mainWindowScale
    overlayScale.value = scaleSettings.overlayScale

    const themeSettings = await invokeGet('GetThemeSettings')
    mainWindowTheme.value = themeSettings.mainWindowTheme
    overlayTheme.value = themeSettings.overlayTheme

    const messageHideSettings = await invokeGet('GetMessageHideSettings')
    mainWindowMessageHideDelay.value = messageHideSettings.mainWindowMessageHideDelay
    overlayMessageHideDelay.value = messageHideSettings.overlayMessageHideDelay

    const clipSettings = await invokeGet('GetClipSettings')
    overlayHideClippedMessages.value = clipSettings.overlayHideClippedMessages

    const systemMessageSettings = await invokeGet('GetSystemMessageSettings')
    overlayHideSystemMessages.value = systemMessageSettings.overlayHideSystemMessages

    const mentionSettings = await invokeGet('GetMentionSettings')
    mentionNicknames.value = mentionSettings.nicknames ?? []

    await nextTick()
    scaleSettingsLoaded = true
    themeSettingsLoaded = true
    messageHideSettingsLoaded = true
    clipSettingsLoaded = true
    systemMessageSettingsLoaded = true
    mentionSettingsLoaded = true
  } catch (err) {
    console.error('[settings.vue] loadState FAILED', err)
  }
}

// Подписки регистрируются один раз, переживают переподключения
// и снимаются автоматически при размонтировании страницы.
on('OnTwitchAuthChanged', (status: TwitchAuthStatus) => {
  twitchAuth.value = status
})

on('OnDonationAlertsAuthChanged', (status: DonationAlertsAuthStatus) => {
  donationAlertsAuth.value = status
})

onConnected(loadState)

// Соединение поднимается в фоне и бесконечно повторяет попытки, ждать его не нужно.
void startSignalR()
</script>

<template>
  <div class="flex h-screen bg-gray-950 text-gray-100 overflow-hidden">

    <nav class="w-44 border-r border-gray-800 flex flex-col pt-6 px-2 shrink-0 h-full">
      <div class="flex flex-col gap-0.5">
        <MenuSettingsItem
          :title="t('settings.general.title')"
          :active="activeRoot === 'general'"
          @click="selectRoot('general')"
        >
          <GeneralSettings />
        </MenuSettingsItem>
        <MenuSettingsItem
          :title="t('settings.appearance.title')"
          :active="activeRoot === 'appearance'"
          @click="selectRoot('appearance')"
        >
          <AppearanceSettings @send-test="sendTestMessages" />
        </MenuSettingsItem>
        <MenuSettingsItem
          :title="t('settings.platforms.title')"
          :active="activeRoot === 'platforms'"
          @click="selectRoot('platforms')"
        >
          <PlatformSettings
            :twitch-channel="state.settings.twitch.channel"
            :twitch-show-stream-uptime="state.settings.twitch.showStreamUptime"
            :vk-video-live-channel="state.settings.vkVideoLive.channel"
            :you-tube-channel="state.settings.youTube.channel"
            :twitch-auth="twitchAuth"
            @save-twitch="changeTwitchChannel"
            @save-vk="changeVkVideoLiveChannel"
            @save-youtube="changeYouTubeChannel"
            @authorize-twitch="authorizeTwitch"
            @logout-twitch="logoutTwitch"
            @update-twitch-show-stream-uptime="updateTwitchShowStreamUptime"
          />
        </MenuSettingsItem>
        <MenuSettingsItem
          :title="t('settings.integrations.title')"
          :active="activeRoot === 'integrations'"
          @click="selectRoot('integrations')"
        >
          <IntegrationsSettings
            :donation-alerts-auth="donationAlertsAuth"
            @authorize-donation-alerts="authorizeDonationAlerts"
            @logout-donation-alerts="logoutDonationAlerts"
          />
        </MenuSettingsItem>
      </div>

      <!-- Выбор языка -->
      <div class="mt-auto pb-4 px-2 flex flex-row justify-center gap-2">
        <button
          v-for="lang in languages"
          :key="lang.code"
          :title="lang.label"
          class="p-1 rounded-md transition-all duration-150"
          :class="currentLanguage === lang.code
            ? 'bg-gray-700 opacity-100'
            : 'opacity-35 hover:opacity-65 hover:bg-gray-800'"
          @click="changeLanguage(lang.code)"
        >
          <img
            :src="`/images/flags/${lang.code}.svg`"
            :alt="lang.label"
            class="w-8 h-5 rounded-sm object-cover"
          />
        </button>
      </div>
    </nav>

    <main id="settings-content" class="flex-1 overflow-y-auto"></main>

  </div>
</template>
