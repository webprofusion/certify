using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Certify.Config;
using Certify.UI.Shared;
using Certify.UI.Windows;

namespace Certify.UI.Controls.ManagedCertificate
{

    /// <summary>
    /// Renders a Task List (Deployment Tasks) 
    /// </summary>
    public partial class TaskList : UserControl
    {
        protected Certify.UI.ViewModel.ManagedCertificateViewModel ItemViewModel => UI.ViewModel.ManagedCertificateViewModel.Current;

        public TaskList()
        {
            InitializeComponent();
        }

        /// <summary>
        /// The task a row's control shows, as held now by the selected item. The selected item is replaced with a refreshed copy
        /// when the service reports an update, so a row's DataContext can be a stale copy, or no task at all once its row is removed
        /// </summary>
        private DeploymentTaskConfig FindCurrentTask(object sender, out ObservableCollection<DeploymentTaskConfig> taskList)
        {
            taskList = null;

            if ((sender as FrameworkElement)?.DataContext is not DeploymentTaskConfig rowTask)
            {
                return null;
            }

            var item = ItemViewModel.SelectedItem;

            foreach (var list in new[] { item?.PreRequestTasks, item?.PostRequestTasks })
            {
                var task = list?.FirstOrDefault(t => t.Id == rowTask.Id);
                if (task != null)
                {
                    taskList = list;
                    return task;
                }
            }

            return null;
        }

        private void EditDeploymentTask_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            var config = FindCurrentTask(sender, out var taskList);
            if (config == null)
            {
                return;
            }

            var isPostRequestTask = taskList == ItemViewModel.SelectedItem.PostRequestTasks;

            var dialog = new EditDeploymentTask(config, isPostRequestTask)
            {
                Owner = Window.GetWindow(this)
            };

            dialog.ShowDialog();
        }

        private async void RunDeploymentTask_Click(object sender, RoutedEventArgs e)
        {
            var task = FindCurrentTask(sender, out _);
            if (task == null)
            {
                return;
            }

            // save main first
            if (ItemViewModel.SelectedItem.IsChanged)
            {
                ViewModel.AppViewModel.Current.ShowNotification("You have unsaved changes.", NotificationType.Error, true);
                return;
            }

            // check if last status was a error
            var msg = "Run task '" + task.TaskName + "' now? The most recent certificate details will be used.";
            var requiresForcedTaskExecute = false;

            if (ItemViewModel.SelectedItem.LastRenewalStatus != Models.RequestState.Success)
            {
                requiresForcedTaskExecute = true;

                msg = "Force task '" + task.TaskName + "' to run now? " + (ItemViewModel.SelectedItem.LastRenewalStatus == null ? "The certificate has not yet been requested and the task will likely fail with errors." : "The last certificate request failed with one or more errors, task run may fail depending on certificate status.");
            }

            if (MessageBox.Show(msg, "Run Task?", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            {
                // execute task now
                Mouse.OverrideCursor = Cursors.Wait;
                var results = await UI.ViewModel.AppViewModel.Current.PerformDeployment(ItemViewModel.SelectedItem.Id, task.Id, isPreviewOnly: false, forceTaskExecute: requiresForcedTaskExecute);
                Mouse.OverrideCursor = Cursors.Arrow;

                if (results.Any(r => r.HasError))
                {
                    var result = results.First(r => r.HasError == true);
                    MessageBox.Show($"The deployment task failed to complete. {result.Title} :: {result.Description}");
                }
                else
                {
                    ViewModel.AppViewModel.Current.ShowNotification("The deployment task completed with no reported errors.");

                }

                ItemViewModel.SelectedItem = await UI.ViewModel.AppViewModel.Current.UpdatedCachedManagedCertificate(ItemViewModel.SelectedItem, true);
            }
        }

        private void DeleteDeploymentTask_Click(object sender, RoutedEventArgs e)
        {
            var task = FindCurrentTask(sender, out _);
            if (task == null)
            {
                return;
            }

            if (MessageBox.Show("Are you sure you wish to delete task '" + task.TaskName + "'?", "Delete Task?", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            {
                // the selected item may have been refreshed while the prompt was open, so remove the task from it as it is now
                var item = ItemViewModel.SelectedItem;
                foreach (var list in new[] { item?.PreRequestTasks, item?.PostRequestTasks })
                {
                    var current = list?.FirstOrDefault(t => t.Id == task.Id);
                    if (current != null)
                    {
                        list.Remove(current);
                    }
                }
            }
        }

        private void TaskStartDrop(object sender, MouseButtonEventArgs e)
        {
            if ((sender as DockPanel)?.DataContext is not DeploymentTaskConfig task)
            {
                return;
            }

            // Package the data.
            var data = new DataObject();
            data.SetData(DataFormats.StringFormat, task.Id);

            // Inititate the drag-and-drop operation.
            DragDrop.DoDragDrop(this, data, DragDropEffects.Move);
        }

        private void TaskCompleteDrop(object sender, DragEventArgs e)
        {
            DeploymentTaskConfig targetTask = null;

            if (e.OriginalSource is TextBlock)
            {
                targetTask = (e.OriginalSource as TextBlock).DataContext as DeploymentTaskConfig;
            }

            if (e.Data.GetDataPresent(DataFormats.StringFormat))
            {
                var context = "PostRequest";

                var droppedTaskId = (string)e.Data.GetData(DataFormats.StringFormat);

                var droppedTask = ItemViewModel.SelectedItem.PostRequestTasks?.FirstOrDefault(t => t.Id == droppedTaskId);

                if (droppedTask == null)
                {
                    context = "PreRequest";
                    droppedTask = ItemViewModel.SelectedItem.PreRequestTasks?.FirstOrDefault(t => t.Id == droppedTaskId);
                }

                if (targetTask != null && droppedTask != null)
                {
                    //get index of target task and insert at that position
                    if (context == "PostRequest")
                    {
                        var targetIndex = ItemViewModel.SelectedItem.PostRequestTasks?.IndexOf(targetTask);
                        if (targetIndex >= 0)
                        {
                            ItemViewModel.SelectedItem.PostRequestTasks.Remove(droppedTask);
                            ItemViewModel.SelectedItem.PostRequestTasks.Insert((int)targetIndex, droppedTask);
                        }
                    }
                    else
                    {
                        var targetIndex = ItemViewModel.SelectedItem.PreRequestTasks?.IndexOf(targetTask);
                        if (targetIndex >= 0)
                        {
                            ItemViewModel.SelectedItem.PreRequestTasks.Remove(droppedTask);
                            ItemViewModel.SelectedItem.PreRequestTasks.Insert((int)targetIndex, droppedTask);
                        }
                    }
                }
                // re-order task list

                e.Effects = DragDropEffects.Move;

            }

            e.Handled = true;
        }
    }
}

