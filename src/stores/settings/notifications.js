import { defineStore } from 'pinia';
import { ref } from 'vue';

import { sharedFeedFiltersDefaults } from '../../shared/constants';

import configRepository from '../../services/config';

// shortcut: VRChat's queue-ready hold time is unverified, raise if slots stay open longer
const ALARM_REPEAT_MAX_MS = 60_000;

/**
 * @param {number} volume - 0 to 1
 * @param {() => void} onEnded
 * @returns {{ ctx: AudioContext; master: GainNode }}
 */
function playAlarmChime(volume, onEnded) {
    const ctx = new AudioContext();
    const master = ctx.createGain();
    master.gain.value = volume;
    master.connect(ctx.destination);
    const envelope = ctx.createGain();
    envelope.connect(master);
    [880, 1320].forEach((frequency, i) => {
        const start = ctx.currentTime + i * 0.15;
        const osc = ctx.createOscillator();
        osc.frequency.value = frequency;
        osc.connect(envelope);
        envelope.gain.setValueAtTime(0.3, start);
        envelope.gain.exponentialRampToValueAtTime(0.001, start + 0.15);
        osc.start(start);
        osc.stop(start + 0.15);
        if (i === 1) {
            osc.onended = () => {
                ctx.close().catch(() => {});
                onEnded();
            };
        }
    });
    return { ctx, master };
}

export const useNotificationsSettingsStore = defineStore('NotificationsSettings', () => {
    const desktopToast = ref('Never');
    const notificationAlarmVolume = ref(100);
    const notificationAlarmRepeat = ref(false);
    let activeAlarmChime = null;
    let alarmRepeatTimer = null;
    const isNotificationAlarmPlaying = ref(false);
    const notificationTTS = ref('Never');
    const notificationTTSNickName = ref(false);
    const inventoryBundleNotifications = ref(true);
    const freeStoreItemNotifications = ref(true);
    const sharedFeedFilters = ref({
        noty: {
            Location: 'Off',
            OnPlayerJoined: 'VIP',
            OnPlayerLeft: 'VIP',
            OnPlayerJoining: 'VIP',
            Online: 'VIP',
            Offline: 'VIP',
            GPS: 'Off',
            Status: 'Off',
            Bio: 'Off',
            invite: 'Friends',
            requestInvite: 'Friends',
            inviteResponse: 'Friends',
            requestInviteResponse: 'Friends',
            boop: 'Friends',
            friendRequest: 'On',
            Friend: 'On',
            Unfriend: 'On',
            DisplayName: 'VIP',
            TrustLevel: 'VIP',
            groupChange: 'On',
            'group.announcement': 'On',
            'group.event.created': 'On',
            'group.event.starting': 'On',
            'group.informative': 'On',
            'group.invite': 'On',
            'group.joinRequest': 'Off',
            'group.transfer': 'On',
            'group.queueReady': 'On',
            'instance.closed': 'On',
            PortalSpawn: 'Everyone',
            Event: 'On',
            External: 'On',
            VideoPlay: 'Off',
            BlockedOnPlayerJoined: 'Off',
            BlockedOnPlayerLeft: 'Off',
            MutedOnPlayerJoined: 'Off',
            MutedOnPlayerLeft: 'Off',
            AvatarChange: 'Off',
            ChatBoxMessage: 'Off',
            Blocked: 'Off',
            Unblocked: 'Off',
            Muted: 'Off',
            Unmuted: 'Off'
        },
        wrist: {
            Location: 'On',
            OnPlayerJoined: 'Everyone',
            OnPlayerLeft: 'Everyone',
            OnPlayerJoining: 'Friends',
            Online: 'Friends',
            Offline: 'Friends',
            GPS: 'Friends',
            Status: 'Friends',
            Bio: 'Off',
            invite: 'Friends',
            requestInvite: 'Friends',
            inviteResponse: 'Friends',
            requestInviteResponse: 'Friends',
            boop: 'Friends',
            friendRequest: 'On',
            Friend: 'On',
            Unfriend: 'On',
            DisplayName: 'Friends',
            TrustLevel: 'Friends',
            groupChange: 'On',
            'group.announcement': 'On',
            'group.event.created': 'On',
            'group.event.starting': 'On',
            'group.informative': 'On',
            'group.invite': 'On',
            'group.joinRequest': 'On',
            'group.transfer': 'On',
            'group.queueReady': 'On',
            'instance.closed': 'On',
            PortalSpawn: 'Everyone',
            Event: 'On',
            External: 'On',
            VideoPlay: 'On',
            BlockedOnPlayerJoined: 'Off',
            BlockedOnPlayerLeft: 'Off',
            MutedOnPlayerJoined: 'Off',
            MutedOnPlayerLeft: 'Off',
            AvatarChange: 'Everyone',
            ChatBoxMessage: 'Off',
            Blocked: 'On',
            Unblocked: 'On',
            Muted: 'On',
            Unmuted: 'On'
        },
        alarm: { ...sharedFeedFiltersDefaults.alarm }
    });
    const isTestTTSVisible = ref(false);
    const notificationTTSVoice = ref(0);
    const TTSvoices = ref([]);
    const notificationTTSTest = ref('');

    async function initNotificationsSettings() {
        const [
            desktopToastConfig,
            queueReadyAlarmConfig,
            notificationAlarmVolumeConfig,
            notificationAlarmRepeatConfig,
            notificationTTSConfig,
            notificationTTSNickNameConfig,
            inventoryBundleNotificationsConfig,
            freeStoreItemNotificationsConfig,
            sharedFeedFiltersConfig,
            notificationTTSVoiceConfig
        ] = await Promise.all([
            configRepository.getString('VRCX_desktopToast', 'Never'),
            configRepository.getBool('VRCX_queueReadyAlarm', false),
            configRepository.getInt('VRCX_notificationAlarmVolume', 100),
            configRepository.getBool('VRCX_notificationAlarmRepeat', false),
            configRepository.getString('VRCX_notificationTTS', 'Never'),
            configRepository.getBool('VRCX_notificationTTSNickName', false),
            configRepository.getBool('VRCX_inventoryBundleNotifications', true),
            configRepository.getBool('VRCX_freeStoreItemNotifications', true),
            configRepository.getString('sharedFeedFilters', JSON.stringify(sharedFeedFiltersDefaults)),
            configRepository.getString('VRCX_notificationTTSVoice', '0')
        ]);

        desktopToast.value = desktopToastConfig;
        notificationAlarmVolume.value = notificationAlarmVolumeConfig;
        notificationAlarmRepeat.value = notificationAlarmRepeatConfig;
        notificationTTS.value = notificationTTSConfig;
        notificationTTSNickName.value = notificationTTSNickNameConfig;
        inventoryBundleNotifications.value = inventoryBundleNotificationsConfig;
        freeStoreItemNotifications.value = freeStoreItemNotificationsConfig;
        sharedFeedFilters.value = JSON.parse(sharedFeedFiltersConfig);
        notificationTTSVoice.value = Number(notificationTTSVoiceConfig);
        TTSvoices.value = speechSynthesis.getVoices();

        initSharedFeedFilters(queueReadyAlarmConfig);

        setTimeout(() => {
            // some workaround for failing to get voice list first run
            updateTTSVoices();
        }, 5000);
    }

    initNotificationsSettings();

    /**
     * @param {string} value
     */
    function setDesktopToast(value) {
        desktopToast.value = value;
        configRepository.setString('VRCX_desktopToast', value);
    }
    /**
     * @param {number} volume - 0 to 1
     */
    function startAlarmChime(volume) {
        const chime = playAlarmChime(volume, () => {
            if (activeAlarmChime !== chime) {
                return;
            }
            if (alarmRepeatTimer) {
                // stopNotificationAlarm clears activeAlarmChime, which cancels the pending restart
                setTimeout(() => {
                    if (activeAlarmChime === chime) {
                        startAlarmChime(notificationAlarmVolume.value / 100);
                    }
                }, 1000);
                return;
            }
            activeAlarmChime = null;
            isNotificationAlarmPlaying.value = false;
        });
        activeAlarmChime = chime;
        isNotificationAlarmPlaying.value = true;
    }
    /**
     * @param {{ repeat?: boolean }} [options] - Repeat: loop until the window is focused, if the setting is on
     */
    function playNotificationAlarm({ repeat = false } = {}) {
        stopNotificationAlarm();
        const volume = notificationAlarmVolume.value / 100;
        if (repeat && notificationAlarmRepeat.value && !document.hasFocus()) {
            alarmRepeatTimer = setTimeout(stopNotificationAlarm, ALARM_REPEAT_MAX_MS);
            window.addEventListener('focus', stopNotificationAlarm);
        }
        startAlarmChime(volume);
    }
    function stopNotificationAlarm() {
        clearTimeout(alarmRepeatTimer);
        alarmRepeatTimer = null;
        window.removeEventListener('focus', stopNotificationAlarm);
        if (activeAlarmChime) {
            activeAlarmChime.ctx.close().catch(() => {});
            activeAlarmChime = null;
        }
        isNotificationAlarmPlaying.value = false;
    }
    /**
     * @param {number} value - 0 to 100
     */
    function setNotificationAlarmVolume(value) {
        notificationAlarmVolume.value = value;
        configRepository.setInt('VRCX_notificationAlarmVolume', value);
        const volume = value / 100;
        if (activeAlarmChime) {
            activeAlarmChime.master.gain.value = volume;
        }
    }
    function setNotificationAlarmRepeat() {
        notificationAlarmRepeat.value = !notificationAlarmRepeat.value;
        configRepository.setBool('VRCX_notificationAlarmRepeat', notificationAlarmRepeat.value);
    }
    /**
     * @param {string} value
     */
    function setNotificationTTS(value) {
        notificationTTS.value = value;
        configRepository.setString('VRCX_notificationTTS', value);
    }
    function setNotificationTTSNickName() {
        notificationTTSNickName.value = !notificationTTSNickName.value;
        configRepository.setBool('VRCX_notificationTTSNickName', notificationTTSNickName.value);
    }
    function setInventoryBundleNotifications() {
        inventoryBundleNotifications.value = !inventoryBundleNotifications.value;
        configRepository.setBool('VRCX_inventoryBundleNotifications', inventoryBundleNotifications.value);
    }
    function setFreeStoreItemNotifications() {
        freeStoreItemNotifications.value = !freeStoreItemNotifications.value;
        configRepository.setBool('VRCX_freeStoreItemNotifications', freeStoreItemNotifications.value);
    }
    /**
     * @param {boolean} queueReadyAlarm
     */
    function initSharedFeedFilters(queueReadyAlarm) {
        if (!sharedFeedFilters.value.noty.Blocked) {
            sharedFeedFilters.value.noty.Blocked = 'Off';
            sharedFeedFilters.value.noty.Unblocked = 'Off';
            sharedFeedFilters.value.noty.Muted = 'Off';
            sharedFeedFilters.value.noty.Unmuted = 'Off';
            sharedFeedFilters.value.wrist.Blocked = 'On';
            sharedFeedFilters.value.wrist.Unblocked = 'On';
            sharedFeedFilters.value.wrist.Muted = 'On';
            sharedFeedFilters.value.wrist.Unmuted = 'On';
        }
        if (!sharedFeedFilters.value.noty['group.announcement']) {
            sharedFeedFilters.value.noty['group.announcement'] = 'On';
            sharedFeedFilters.value.noty['group.informative'] = 'On';
            sharedFeedFilters.value.noty['group.invite'] = 'On';
            sharedFeedFilters.value.noty['group.joinRequest'] = 'Off';
            sharedFeedFilters.value.wrist['group.announcement'] = 'On';
            sharedFeedFilters.value.wrist['group.informative'] = 'On';
            sharedFeedFilters.value.wrist['group.invite'] = 'On';
            sharedFeedFilters.value.wrist['group.joinRequest'] = 'On';
        }
        if (!sharedFeedFilters.value.noty['group.event.created']) {
            sharedFeedFilters.value.noty['group.event.created'] = sharedFeedFilters.value.noty['group.announcement'];
            sharedFeedFilters.value.wrist['group.event.created'] = sharedFeedFilters.value.wrist['group.announcement'];
            sharedFeedFilters.value.noty['group.event.starting'] = sharedFeedFilters.value.noty['group.announcement'];
            sharedFeedFilters.value.wrist['group.event.starting'] = sharedFeedFilters.value.wrist['group.announcement'];
        }
        if (!sharedFeedFilters.value.noty['group.queueReady']) {
            sharedFeedFilters.value.noty['group.queueReady'] = 'On';
            sharedFeedFilters.value.wrist['group.queueReady'] = 'On';
        }
        if (!sharedFeedFilters.value.noty['instance.closed']) {
            sharedFeedFilters.value.noty['instance.closed'] = 'On';
            sharedFeedFilters.value.wrist['instance.closed'] = 'On';
        }
        if (!sharedFeedFilters.value.noty.External) {
            sharedFeedFilters.value.noty.External = 'On';
            sharedFeedFilters.value.wrist.External = 'On';
        }
        if (!sharedFeedFilters.value.noty.groupChange) {
            sharedFeedFilters.value.noty.groupChange = 'On';
            sharedFeedFilters.value.wrist.groupChange = 'On';
        }
        if (!sharedFeedFilters.value.noty['group.transfer']) {
            sharedFeedFilters.value.noty['group.transfer'] = 'On';
            sharedFeedFilters.value.wrist['group.transfer'] = 'On';
        }
        if (!sharedFeedFilters.value.noty.boop || sharedFeedFilters.value.noty.boop === 'On') {
            sharedFeedFilters.value.noty.boop = 'Friends';
        }
        if (!sharedFeedFilters.value.wrist.boop || sharedFeedFilters.value.wrist.boop === 'On') {
            sharedFeedFilters.value.wrist.boop = 'Friends';
        }
        if (!sharedFeedFilters.value.alarm) {
            sharedFeedFilters.value.alarm = { ...sharedFeedFiltersDefaults.alarm };
            if (queueReadyAlarm) {
                sharedFeedFilters.value.alarm['group.queueReady'] = 'On';
            }
            configRepository.setString('sharedFeedFilters', JSON.stringify(sharedFeedFilters.value));
            configRepository.remove('VRCX_queueReadyAlarm');
        }
        if (!sharedFeedFilters.value.noty.Bio) {
            sharedFeedFilters.value.noty.Bio = 'Off';
            sharedFeedFilters.value.wrist.Bio = 'Off';
            sharedFeedFilters.value.alarm.Bio = 'Off';
        }
    }
    function setNotificationTTSVoice(index) {
        notificationTTSVoice.value = index;
        configRepository.setString('VRCX_notificationTTSVoice', notificationTTSVoice.value.toString());
    }

    function getTTSVoiceName() {
        let voices;
        if (WINDOWS) {
            voices = speechSynthesis.getVoices();
        } else {
            voices = TTSvoices.value;
        }
        if (voices.length === 0) {
            return '';
        }
        if (notificationTTSVoice.value >= voices.length) {
            setNotificationTTSVoice(0);
        }
        return voices[notificationTTSVoice.value].name;
    }

    async function changeTTSVoice(index) {
        setNotificationTTSVoice(index);
        let voices;
        if (WINDOWS) {
            voices = speechSynthesis.getVoices();
        } else {
            voices = TTSvoices.value;
        }
        if (voices.length === 0) {
            return;
        }
        const voiceName = voices[index].name;
        speechSynthesis.cancel();
        speak(voiceName);
    }

    function updateTTSVoices() {
        TTSvoices.value = speechSynthesis.getVoices();
        if (LINUX) {
            const voices = speechSynthesis.getVoices();
            let uniqueVoices = [];
            voices.forEach((voice) => {
                if (!uniqueVoices.some((v) => v.lang === voice.lang)) {
                    uniqueVoices.push(voice);
                }
            });
            uniqueVoices = uniqueVoices.filter((v) => v.lang.startsWith('en'));
            TTSvoices.value = uniqueVoices;
        }
    }
    async function saveNotificationTTS(value) {
        speechSynthesis.cancel();
        if ((await configRepository.getString('VRCX_notificationTTS')) === 'Never' && value !== 'Never') {
            speak('Notification text-to-speech enabled');
        }
        setNotificationTTS(value);
    }

    function testNotificationTTS() {
        speechSynthesis.cancel();
        speak(notificationTTSTest.value);
    }

    function speak(text) {
        const tts = new SpeechSynthesisUtterance();
        const voices = speechSynthesis.getVoices();
        if (voices.length === 0) {
            return;
        }
        let index = 0;
        if (notificationTTSVoice.value < voices.length) {
            index = notificationTTSVoice.value;
        }
        tts.voice = voices[index];
        tts.text = text;
        speechSynthesis.speak(tts);
    }

    return {
        desktopToast,
        notificationAlarmVolume,
        notificationAlarmRepeat,
        isNotificationAlarmPlaying,
        notificationTTS,
        notificationTTSNickName,
        inventoryBundleNotifications,
        freeStoreItemNotifications,
        sharedFeedFilters,
        isTestTTSVisible,
        notificationTTSVoice,
        TTSvoices,
        notificationTTSTest,

        setDesktopToast,
        playNotificationAlarm,
        stopNotificationAlarm,
        setNotificationAlarmVolume,
        setNotificationAlarmRepeat,
        setNotificationTTS,
        setNotificationTTSNickName,
        setInventoryBundleNotifications,
        setFreeStoreItemNotifications,
        getTTSVoiceName,
        changeTTSVoice,
        saveNotificationTTS,
        testNotificationTTS,
        speak
    };
});
