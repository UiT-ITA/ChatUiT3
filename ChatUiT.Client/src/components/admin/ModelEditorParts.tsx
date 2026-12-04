import React, { useId, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { useTranslation } from 'react-i18next';
import { deleteModel, testModel } from '../../services/adminService';
import { loadAdminData } from '../../services/adminDataService';
import type { CatalogModelDto, EndpointDto, ModelTestResultDto, UserRole } from '../../types/admin';
import { Icon } from '../common/Icon';
import Select from '../common/Select';
import Checkbox, { CheckboxGroup } from '../common/Checkbox';
import Field from '../common/Field';
import Button from '../common/Button';
import { ConfirmDialog } from '../common/Dialog';
import type { ModelIdOption } from './modelEditorShared';
import { ALL_ROLES } from '../../types/admin';
import { MODEL_MAKERS, type ModelMaker } from '../../types/modelModels';
import { Autocomplete, AutocompleteContent, AutocompleteGroup, AutocompleteGroupLabel, AutocompleteInput, AutocompleteItem, AutocompleteLabel, AutocompleteList, AutocompleteTrigger } from '@ui-sdk/react/autocomplete';
import { OptionContent } from '../common/Listbox';
import { floatingPanelClass } from '../common/floatingPanel';
import { spacePx } from '../common/layout';
import FormFooter from '../common/FormFooter';
import Text from '../common/Text';
import { ErrorCode, errorText } from '../../errors/errorCodes';

/** The fields and footer every model type's editor shares. */

export const EndpointSelect: React.FC<{ value: string; endpoints: EndpointDto[]; onChange: (value: string) => void }> = ({ value, endpoints, onChange }) => {
  const { t } = useTranslation();
  return (
    <Select label={t('admin.models.fields.endpoint')} value={value} onChange={onChange}>
      {value === '' && (
        <option value="" disabled>{t('admin.models.fields.endpointNone')}</option>
      )}
      {endpoints.map(ep => (
        <option key={ep.id} value={ep.id}>
          {ep.url} ({t(`admin.endpointType.${ep.endpointType}`)})
        </option>
      ))}
    </Select>
  );
};

/** The company that made the model. Picks the logo shown next to the model name. */
export const MakerSelect: React.FC<{ value: ModelMaker | null; onChange: (value: ModelMaker | null) => void }> = ({ value, onChange }) => {
  const { t } = useTranslation();
  return (
    <Select
      label={t('admin.models.fields.maker')}
      description={t('admin.models.fields.makerHint')}
      value={value ?? ''}
      onChange={next => onChange(next === '' ? null : next as ModelMaker)}
    >
      <option value="">{t('admin.models.fields.makerNone')}</option>
      {MODEL_MAKERS.map(maker => (
        <option key={maker} value={maker}>{t(`admin.modelMaker.${maker}`)}</option>
      ))}
    </Select>
  );
};

/** A text input for the model id that also offers known ids: ids matching the text first, the rest under "other". */
export const ModelIdField: React.FC<{ value: string; options: ModelIdOption[]; onChange: (value: string) => void }> = ({ value, options, onChange }) => {
  const { t } = useTranslation();
  const boxId = useId();
  const query = value.trim().toLowerCase();
  const isMatch = (option: ModelIdOption) =>
    !!query && (option.value.toLowerCase().includes(query) || (option.detail?.toLowerCase().includes(query) ?? false));
  const matches = options.filter(isMatch);
  const others = options.filter(option => !isMatch(option));
  const item = (option: ModelIdOption) => (
    <AutocompleteItem key={option.value} value={option.value}>
      <OptionContent trailing={option.detail}>
        {option.value}
        {option.added && <Icon name="check" color="accent" label={t('admin.models.fields.modelIdAdded')} />}
      </OptionContent>
    </AutocompleteItem>
  );

  return (
    <Autocomplete value={value} onValueChange={onChange} filter={false} openOnFocus>
      <div className="field">
        <AutocompleteLabel className="field__label t-label">{t('admin.models.fields.modelId')}</AutocompleteLabel>
        <div id={boxId} className="input-box input-box--medium input-box--full-width text-input">
          <AutocompleteInput className="input-box__input t-body" placeholder={t('admin.models.fields.modelIdPlaceholder')} />
          {options.length > 0 && (
            <AutocompleteTrigger className="input-box__adornment input-box__button" aria-label={t('admin.models.fields.modelId')}>
              <Icon name="arrowDown" size="md" />
            </AutocompleteTrigger>
          )}
        </div>
      </div>
      <AutocompleteContent anchor={`#${boxId}`} sideOffset={spacePx('xs')} className={floatingPanelClass()} style={{ width: 'var(--anchor-width)' }}>
        <AutocompleteList>
          {matches.map(item)}
          {others.length > 0 && (
            <AutocompleteGroup>
              {matches.length > 0 && <AutocompleteGroupLabel className="option-group__label t-caption">{t('admin.models.fields.modelIdOther')}</AutocompleteGroupLabel>}
              {others.map(item)}
            </AutocompleteGroup>
          )}
        </AutocompleteList>
      </AutocompleteContent>
    </Autocomplete>
  );
};

/** Picks a catalog entry to prefill from. '' is custom values. */
export function KnownModelSelect<T extends CatalogModelDto>({ catalog, value, onSelect, onClear }: {
  catalog: T[];
  value: string;
  onSelect: (entry: T) => void;
  onClear: () => void;
}) {
  const { t } = useTranslation();
  return (
    <Select
      label={t('admin.models.fields.knownModel')}
      description={t('admin.models.fields.knownModelHint')}
      value={value}
      onChange={(selected) => {
        const entry = catalog.find(c => c.modelId === selected);
        if (entry) onSelect(entry);
        else onClear();
      }}
    >
      <option value="">{t('admin.models.fields.knownModelCustom')}</option>
      {catalog.map(entry => (
        <option key={entry.modelId} value={entry.modelId}>
          {entry.displayName} ({t(`admin.endpointType.${entry.provider}`)})
        </option>
      ))}
    </Select>
  );
}

export const AllowedRolesField: React.FC<{ value: UserRole[]; onChange: (roles: UserRole[]) => void }> = ({ value, onChange }) => {
  const { t } = useTranslation();
  return (
    <Field
      label={t('admin.models.fields.allowedRoles')}
      description={value.length === 0 ? t('admin.models.fields.allowedRolesRequired') : undefined}
    >
      <CheckboxGroup value={value} onChange={roles => onChange(roles as UserRole[])}>
        {ALL_ROLES.map(role => (
          <Checkbox key={role} value={role}>{t(`roles.${role}`)}</Checkbox>
        ))}
      </CheckboxGroup>
    </Field>
  );
};

/** Test and delete for a saved model. Testing is off while the form has unsaved changes. */
export const ModelEditorFooter: React.FC<{ modelId: string; dirty: boolean }> = ({ modelId, dirty }) => {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const [testing, setTesting] = useState(false);
  const [testResult, setTestResult] = useState<ModelTestResultDto | null>(null);
  const [confirmDelete, setConfirmDelete] = useState(false);

  const handleTest = async () => {
    if (testing) return;
    setTesting(true);
    setTestResult(null);
    try {
      setTestResult(await testModel(modelId));
    } catch (error) {
      setTestResult({ success: false, error: errorText(error, ErrorCode.ModelTestFailed, t('admin.models.test.failed')) });
    } finally {
      setTesting(false);
    }
  };

  const handleDelete = async () => {
    try {
      await deleteModel(modelId);
      await loadAdminData(true);
      navigate('/admin/models');
    } catch (error) {
      console.error('Failed to delete model:', error);
    }
  };

  return (
    <>
      <FormFooter>
        <Button
          variant="secondary"
          onClick={handleTest}
          disabled={testing || dirty}
          title={dirty ? t('admin.models.test.saveFirst') : undefined}
        >
          {testing ? t('admin.models.test.running') : t('admin.models.test.button')}
        </Button>
        {testResult?.success && (
          <Icon name="check" size="lg" color="success" label={testResult.response ?? undefined} />
        )}
        {testResult && !testResult.success && (
          <Text variant="caption" tone="danger" breakWord>{testResult.error}</Text>
        )}
        <Button variant="danger" ml="auto" onClick={() => setConfirmDelete(true)}>
          {t('admin.models.actions.delete')}
        </Button>
      </FormFooter>

      <ConfirmDialog
        isOpen={confirmDelete}
        title={t('admin.models.dialog.delete.title')}
        message={t('admin.models.dialog.delete.confirm')}
        confirmLabel={t('admin.models.actions.delete')}
        onConfirm={handleDelete}
        onCancel={() => setConfirmDelete(false)}
      />
    </>
  );
};
