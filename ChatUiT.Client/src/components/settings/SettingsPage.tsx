import React, { useState } from 'react';
import { useSignals } from '@preact/signals-react/runtime';
import { useParams } from 'react-router-dom';
import { useTranslation } from 'react-i18next';
import { useSettings } from '../../hooks/useSettings';
import { SettingsService } from '../../services/settingsService';
import { settingsTab } from '../../types/settingsModels';
import { getUserProfile, updateUserProfile, type UserProfile } from '../../services/userProfileService';
import { CHAT_RETENTION_PERIODS, getChatRetention, updateChatRetention, type ChatRetention, type ChatRetentionPeriod } from '../../services/chatRetentionService';
import Select from '../common/Select';
import TextInput from '../common/TextInput';
import TextArea from '../common/TextArea';
import { Switch, SwitchThumb } from '@ui-sdk/react/switch';
import Button from '../common/Button';
import Stack from '../common/Stack';
import SegmentedControl from '../common/SegmentedControl';
import { ConfirmDialog } from '../common/Dialog';
import { usePreference } from '@ui-sdk/react/preferences';
import { chatBackground, colorScheme, textSize, theme as themePreference } from '../../services/appearance';
import PageTitleBar from '../common/PageTitleBar';
import Page from '../common/Page';
import Text from '../common/Text';
import Grid from '../common/Grid';
import ChoiceCard from '../common/ChoiceCard';
import { RadioGroup } from '@ui-sdk/react/radio';
import SectionLabel from '../common/SectionLabel';
import SettingRow from '../common/SettingRow';
import Flag from '../common/Flag';
import './SettingsPage.css';

/** A miniature of the app in a theme and colour scheme, or the page's scheme without one; 'system' shows the light scene and the dark scene side by side. */
const ThemePreview: React.FC<{ theme: string; scheme?: string }> = ({ theme, scheme }) => (
  <span className="theme-preview">
    {(scheme === 'system' ? ['light', 'dark'] : [scheme]).map((sceneScheme) => (
      <span key={sceneScheme ?? 'page'} className="theme-preview__scene" data-theme={theme} data-color-scheme={sceneScheme}>
        <span className="theme-preview__rail" />
        <span className="theme-preview__content">
          <span className="theme-preview__bar theme-preview__bar--1" />
          <span className="theme-preview__bar theme-preview__bar--2" />
          <span className="theme-preview__button" />
        </span>
      </span>
    ))}
  </span>
);

interface ProfileFieldProps {
  field: keyof UserProfile;
  profile: UserProfile;
  label: string;
  placeholder: string;
  multiline?: boolean;
}

// Edits locally and saves to the server on blur, so a keystroke is not a request.
const ProfileField: React.FC<ProfileFieldProps> = ({ field, profile, label, placeholder, multiline }) => {
  const [draft, setDraft] = useState(profile[field]);
  const [synced, setSynced] = useState(profile[field]);
  if (profile[field] !== synced) {
    setSynced(profile[field]);
    setDraft(profile[field]);
  }

  const save = () => {
    if (draft !== profile[field]) {
      updateUserProfile({ [field]: draft }).catch((error) => console.error('Failed to save profile:', error));
    }
  };

  const props = { label, placeholder, maxWidth: 'md' as const, value: draft, onChange: setDraft, onBlur: save };
  return multiline ? <TextArea {...props} rows={4} /> : <TextInput {...props} />;
};

const SettingsPage: React.FC = () => {
  const { t } = useTranslation();
  const { tab } = useParams<{ tab?: string }>();
  const { settings, updateSetting } = useSettings();
  const [confirmDeleteAll, setConfirmDeleteAll] = useState(false);
  useSignals();
  const profile = getUserProfile().value;
  const themeName = usePreference(themePreference).value;
  const scheme = usePreference(colorScheme).value;
  const size = usePreference(textSize).value;
  const background = usePreference(chatBackground).value;

  const retention = getChatRetention().value;
  const [exporting, setExporting] = useState(false);

  const activeTab = settingsTab(tab);

  const saveRetention = (patch: Partial<ChatRetention>) => {
    updateChatRetention(patch).catch((error) => console.error('Failed to save chat retention:', error));
  };

  const exportData = async () => {
    setExporting(true);
    try {
      await SettingsService.exportData(settings.exportFormat);
    } catch (error) {
      console.error('Failed to export chats:', error);
    } finally {
      setExporting(false);
    }
  };

  return (
    <Page fill="grow" flow="block">
      <Text as="h1" variant="page-title">{t(`settings.categories.${activeTab}`)}</Text>
      <PageTitleBar />

      {activeTab === 'appearance' && (
        <>
          <SectionLabel hint={t('settings.theme.description')}>{t('settings.theme.title')}</SectionLabel>
          <RadioGroup value={themeName} onValueChange={value => themePreference.set(value as typeof themeName)} aria-label={t('settings.theme.title')}>
            <Grid columns={2} gap="md">
              {themePreference.values.map((theme) => (
                <ChoiceCard key={theme} value={theme} label={t(`settings.theme.${theme}`)}>
                  <ThemePreview theme={theme} />
                </ChoiceCard>
              ))}
            </Grid>
          </RadioGroup>

          <SectionLabel hint={t('settings.mode.description')}>{t('settings.mode.title')}</SectionLabel>
          <RadioGroup value={scheme} onValueChange={value => colorScheme.set(value as typeof scheme)} aria-label={t('settings.mode.title')}>
            <Grid columns={3} narrowColumns={2} gap="md">
              {(['light', 'dark', 'system'] as const).map((mode) => (
                <ChoiceCard key={mode} value={mode} label={t(`settings.mode.${mode}`)}>
                  <ThemePreview theme={themeName} scheme={mode} />
                </ChoiceCard>
              ))}
            </Grid>
          </RadioGroup>

          <SectionLabel>{t('settings.textScale.title')}</SectionLabel>
          <SegmentedControl
            label={t('settings.textScale.title')}
            stretch
            value={size}
            onChange={(value) => textSize.set(value)}
            options={textSize.values.map((size) => ({
              value: size,
              label: t(`settings.textScale.${size === 'xl' ? 'extraLarge' : size}`),
            }))}
          />

          <SectionLabel>{t('settings.chatBackground.title')}</SectionLabel>
          <SegmentedControl
            label={t('settings.chatBackground.title')}
            stretch
            maxWidth="sm"
            value={background}
            onChange={(value) => chatBackground.set(value)}
            options={chatBackground.values.map((value) => ({
              value,
              label: t(`settings.chatBackground.${value}`),
            }))}
          />

          <SectionLabel>{t('settings.language.title')}</SectionLabel>
          <SegmentedControl
            label={t('settings.language.title')}
            stretch
            maxWidth="sm"
            value={settings.language}
            onChange={(language) => updateSetting('language', language)}
            options={[
              { value: 'en-US', label: 'English', leading: <Flag src="/gb.svg" /> },
              { value: 'no-NB', label: 'Norsk', leading: <Flag src="/no.svg" /> },
            ]}
          />
        </>
      )}

      {activeTab === 'personalization' && profile && (
        <Stack gap="xl">
          {([['displayName', 'name'], ['jobRole', 'jobRole'], ['answerPreferences', 'customInstructions']] as const).map(([field, key]) => (
            <ProfileField
              key={field}
              field={field}
              profile={profile}
              label={t(`settings.personalization.${key}.title`)}
              placeholder={t(`settings.personalization.${key}.placeholder`)}
              multiline={field === 'answerPreferences'}
            />
          ))}
        </Stack>
      )}

      {activeTab === 'dataControl' && (
        <>
          <SettingRow label={t('settings.dataControl.retentionPeriod.title')}>
            <Select
              value={retention?.period ?? 'forever'}
              onChange={(value) => saveRetention({ period: value as ChatRetentionPeriod })}
              disabled={!retention}
              inline
              minWidth="2xs"
            >
              {CHAT_RETENTION_PERIODS.map((period) => (
                <option key={period} value={period}>{t(`settings.dataControl.retentionPeriod.${period}`)}</option>
              ))}
            </Select>
          </SettingRow>

          <SettingRow label={t('settings.dataControl.autoDelete.title')}>
            <Switch
              checked={retention?.autoDelete ?? false}
              onCheckedChange={(checked) => saveRetention({ autoDelete: checked })}
              disabled={!retention}
              aria-label={t('settings.dataControl.autoDelete.title')}
            >
              <SwitchThumb />
            </Switch>
          </SettingRow>

          <SettingRow label={t('settings.dataControl.exportFormat.title')}>
            <Select
              value={settings.exportFormat}
              onChange={(value) => updateSetting('exportFormat', value as typeof settings.exportFormat)}
              inline
              minWidth="2xs"
            >
              {['json', 'markdown', 'txt'].map((format) => (
                <option key={format} value={format}>{t(`settings.dataControl.exportFormat.${format}`)}</option>
              ))}
            </Select>
          </SettingRow>

          <Stack direction="row" align="center" gap="md" mt="2xl" pt="xl" border borderSide="top">
            <Button variant="secondary" onClick={exportData} disabled={exporting}>
              {t('settings.dataControl.exportData.button')}
            </Button>
            <Button variant="danger" onClick={() => setConfirmDeleteAll(true)}>
              {t('settings.dataControl.deleteAll.button')}
            </Button>
          </Stack>
        </>
      )}

      <ConfirmDialog
        isOpen={confirmDeleteAll}
        title={t('settings.dataControl.deleteAll.title')}
        message={t('settings.dataControl.deleteAll.confirm')}
        confirmLabel={t('settings.dataControl.deleteAll.button')}
        onConfirm={async () => {
          await SettingsService.deleteAllData();
          setConfirmDeleteAll(false);
        }}
        onCancel={() => setConfirmDeleteAll(false)}
      />
    </Page>
  );
};

export default SettingsPage;
