import React from 'react';
import { Icon, type IconSize } from '../common/Icon';
import { cx } from '../common/layout';
import { ASSISTANT_ICON_NAMES, type AssistantIconId } from '../../types/assistantModels';
import './AssistantIcon.css';

interface AssistantIconProps {
  icon?: AssistantIconId | null;
  size?: IconSize;
  className?: string;
}

/** An assistant's icon in the accent colour. Decorative. */
const AssistantIcon: React.FC<AssistantIconProps> = ({ icon, size = 'md', className }) => (
  <span className={cx('assistant-icon', `assistant-icon--${size}`, className)} aria-hidden="true">
    <Icon name={ASSISTANT_ICON_NAMES[icon ?? 'robot'] ?? 'assistants'} size={size} />
  </span>
);

export default AssistantIcon;
