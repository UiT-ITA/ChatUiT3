import React, { useEffect } from 'react';
import { useParams, useNavigate, useSearchParams, Navigate } from 'react-router-dom';
import { useTranslation } from 'react-i18next';
import { useSignals } from '@preact/signals-react/runtime';
import { adminEndpointsSignal, adminModelsSignal, adminAssistantsSignal, adminToolsSignal, adminInternalAgentsSignal, loadAdminData } from '../../services/adminDataService';
import EndpointEditor from './EndpointEditor';
import LanguageModelEditor from './LanguageModelEditor';
import ImageModelEditor from './ImageModelEditor';
import AdminAssistantEditor from './AdminAssistantEditor';
import SettingsEditor from './SettingsEditor';
import ToolEditor from './ToolEditor';
import InternalAgentEditor from './InternalAgentEditor';
import { toolboxLabel, ADMIN_DOMAINS, ADMIN_DOMAIN_ICONS, ADMIN_SETTINGS_PAGES, type AdminDomain, type AdminSettingsPage, type ModelDto } from '../../types/admin';
import { MODEL_MAKER_ICONS, MODEL_TYPES, type ModelType } from '../../types/modelModels';
import ClassificationBadge from '../classification/ClassificationBadge';
import { Icon } from '../common/Icon';
import Button from '../common/Button';
import { List, ListItem } from '../common/List';
import Badge from '../common/Badge';
import Stack from '../common/Stack';
import PageTitleBar from '../common/PageTitleBar';
import EmptyNote from '../common/EmptyNote';
import Page, { PageIntro } from '../common/Page';
import Text from '../common/Text';
import { ErrorCode, formatError } from '../../errors/errorCodes';

const AdminPage: React.FC = () => {
  useSignals();
  const { t } = useTranslation();
  const { tab, id } = useParams<{ tab?: string; id?: string }>();
  const [searchParams] = useSearchParams();
  const navigate = useNavigate();

  const endpoints = adminEndpointsSignal.value;
  const models = adminModelsSignal.value;
  const assistants = adminAssistantsSignal.value;
  const tools = adminToolsSignal.value;
  const internalAgents = adminInternalAgentsSignal.value;

  const modelNameById = (id: string) =>
    models?.find(m => m.id === id)?.modelName ?? t('admin.settings.fields.none');

  useEffect(() => {
    loadAdminData();
  }, []);

  // Title, accent bar and intro shared by the admin overview and every domain overview
  const renderHeading = (title: string, intro: string) => (
    <>
      <Text as="h1" variant="page-title">{title}</Text>
      <PageTitleBar />
      <PageIntro>{intro}</PageIntro>
    </>
  );

  const renderLoading = () => <EmptyNote>{t('common.loading')}</EmptyNote>;

  // A domain overview: the heading, then the rows once loaded, with an empty row and an add button where the domain has them
  const renderDomain = (title: string, intro: string, rows: React.ReactNode[] | undefined, empty?: string, add?: { label: string; path: string }) => {
    const list = rows !== undefined && (
      <List bordered>
        {rows.length === 0 && empty && <EmptyNote variant="row">{empty}</EmptyNote>}
        {rows}
      </List>
    );
    return (
      <>
        {renderHeading(title, intro)}
        {rows === undefined ? renderLoading() : add ? (
          <Stack gap="sm">
            {list}
            <Button variant="dashed" startIcon="add" fullWidth onClick={() => navigate(add.path)}>{add.label}</Button>
          </Stack>
        ) : list}
      </>
    );
  };

  const renderEndpoints = () => renderDomain(
    t('admin.tabs.endpoints'),
    t('admin.domains.endpoints'),
    endpoints?.map((endpoint) => (
      <ListItem
        key={endpoint.id}
        onClick={() => navigate(`/admin/endpoints/${endpoint.id}`)}
        title={endpoint.url}
        trailing={t(`admin.endpointType.${endpoint.endpointType}`)}
      />
    )),
    t('admin.endpoints.list.empty'),
    { label: t('admin.endpoints.add.title'), path: '/admin/endpoints/new' },
  );

  // What a model row shows after its name: the classification and id for a language model, the API and id for an image model
  const modelTrailing = (model: ModelDto) => model.type === 'Language'
    ? <><ClassificationBadge classification={model.classification} />{model.modelId}</>
    : <>{t(`admin.imageApi.${model.imageApi}`)} · {model.modelId}</>;

  // One section per model type. Voice has no API yet, so it has no add button.
  const renderModelSection = (type: ModelType, all: ModelDto[]) => {
    const ofType = all.filter(model => model.type === type);
    return (
      <Stack key={type} gap="sm" mb="xl">
        <Text as="h2" variant="overline">{t(`admin.modelTypes.${type}.title`)}</Text>
        <List bordered>
          {ofType.length === 0 && (
            <EmptyNote variant="row">{t(`admin.modelTypes.${type}.empty`)}</EmptyNote>
          )}
          {ofType.map((model) => (
            <ListItem
              key={model.id}
              onClick={() => navigate(`/admin/models/${model.id}`)}
              title={model.modelName}
              leading={model.maker ? <Icon name={MODEL_MAKER_ICONS[model.maker]} size="md" color="secondary" label={t(`admin.modelMaker.${model.maker}`)} /> : undefined}
              description={endpoints?.find(e => e.id === model.endpointId)?.url ?? ''}
              trailing={modelTrailing(model)}
            />
          ))}
        </List>
        {type !== 'Voice' && (
          <Button variant="dashed" startIcon="add" fullWidth onClick={() => navigate(`/admin/models/new?type=${type}`)}>
            {t(`admin.modelTypes.${type}.add`)}
          </Button>
        )}
      </Stack>
    );
  };

  const renderModels = () => (
    <>
      {renderHeading(t('admin.tabs.models'), t('admin.domains.models'))}
      {models === undefined ? renderLoading() : MODEL_TYPES.map(type => renderModelSection(type, models))}
    </>
  );

  // A new model opens the editor for the type in the query; an existing one the editor for its own type
  const renderModelEditor = (modelId: string) => {
    if (modelId === 'new') {
      const type = searchParams.get('type');
      if (type === 'Language') return <LanguageModelEditor />;
      if (type === 'Image') return <ImageModelEditor />;
      return <Navigate to="/admin/models" replace />;
    }
    if (models === undefined) return renderLoading();
    const model = models.find(m => m.id === modelId);
    if (!model) return <EmptyNote>{formatError(t('common.notFound'), ErrorCode.AdminItemNotFound)}</EmptyNote>;
    return model.type === 'Image' ? <ImageModelEditor key={modelId} modelId={modelId} /> : <LanguageModelEditor key={modelId} modelId={modelId} />;
  };

  const renderAssistants = () => renderDomain(
    t('admin.tabs.assistants'),
    t('admin.domains.assistants'),
    assistants?.map((assistant) => (
      <ListItem
        key={assistant.id}
        onClick={() => navigate(`/admin/assistants/${assistant.id}`)}
        title={assistant.name}
        description={assistant.description}
      />
    )),
    t('admin.assistants.list.empty'),
    { label: t('admin.assistants.add.title'), path: '/admin/assistants/new' },
  );

  const renderTools = () => renderDomain(
    t('admin.tabs.tools'),
    t('admin.domains.tools'),
    tools?.map((tool) => (
      <ListItem
        key={tool.id}
        onClick={() => navigate(`/admin/tools/${tool.id}`)}
        title={toolboxLabel(tool, tools)}
        description={tool.description}
        trailing={<ClassificationBadge classification={tool.classification} />}
      />
    )),
    t('admin.tools.list.empty'),
  );

  // Every internal agent definition and the model it runs on.
  const renderInternalAgents = () => renderDomain(
    t('admin.agents.title'),
    t('admin.agents.intro'),
    internalAgents?.map((agent) => (
      <ListItem
        key={agent.id}
        onClick={() => navigate(`/admin/agents/${agent.id}`)}
        title={agent.name}
        description={agent.description}
        trailing={agent.modelId ? modelNameById(agent.modelId) : t('admin.agents.meta.notSet')}
      />
    )),
  );

  const domainCounts: Record<AdminDomain, number | undefined> = {
    endpoints: endpoints?.length,
    models: models?.length,
    assistants: assistants?.length,
    tools: tools?.length,
    agents: internalAgents?.length,
    settings: undefined,
  };

  // Admin overview — one row per domain; clicking a row opens that domain
  const renderOverview = () => (
    <>
      {renderHeading(t('contextColumn.admin'), t('admin.intro'))}
      <List layout="tiles">
        {ADMIN_DOMAINS.map((domain) => (
          <ListItem
            key={domain}
            onClick={() => navigate(domain === 'settings' ? `/admin/settings/${ADMIN_SETTINGS_PAGES[0]}` : `/admin/${domain}`)}
            title={t(`admin.tabs.${domain}`)}
            titleAside={domainCounts[domain] !== undefined ? <Badge tone="accent" count>{domainCounts[domain]}</Badge> : null}
            description={t(`admin.domains.${domain}`)}
            leading={<Icon name={ADMIN_DOMAIN_ICONS[domain]} size="md" color="secondary" />}
            trailing={<Icon name="chevronRight" size="sm" color="muted" />}
          />
        ))}
      </List>
    </>
  );

  const renderContent = () => {
    if (tab === 'settings') {
      if (!ADMIN_SETTINGS_PAGES.includes(id as AdminSettingsPage)) {
        return <Navigate to={`/admin/settings/${ADMIN_SETTINGS_PAGES[0]}`} replace />;
      }
      return <SettingsEditor />;
    }
    if (id) {
      if (tab === 'endpoints') return <EndpointEditor endpointId={id === 'new' ? undefined : id} />;
      if (tab === 'models') return renderModelEditor(id);
      if (tab === 'assistants') return <AdminAssistantEditor key={id} assistantId={id === 'new' ? undefined : id} />;
      if (tab === 'tools') return <ToolEditor key={id} toolId={id} />;
      if (tab === 'agents') return <InternalAgentEditor key={id} agentId={id} />;
    }
    if (tab === 'endpoints') return renderEndpoints();
    if (tab === 'models') return renderModels();
    if (tab === 'assistants') return renderAssistants();
    if (tab === 'tools') return renderTools();
    if (tab === 'agents') return renderInternalAgents();
    return renderOverview();
  };

  return (
    <Page>
      {renderContent()}
    </Page>
  );
};

export default AdminPage;
