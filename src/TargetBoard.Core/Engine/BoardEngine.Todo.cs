using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using TargetBoard.Core.History;
using TargetBoard.Core.Models;

namespace TargetBoard.Core.Engine {

    /// <summary>A target in your sequences with the same name as a to-do entry.</summary>
    public sealed record TodoMatch(string TargetId, string TargetName, string SourceFile);

    /// <summary>A to-do entry as the board shows it.</summary>
    public sealed record TodoView(string Id, string Name, DateTime AddedUtc, DateTime? DoneUtc, IReadOnlyList<TodoMatch> Matches) {
        public bool Done => DoneUtc != null;
    }

    public enum TodoAddResult { Added, AlreadyListed, Reopened, Empty }

    public enum TodoRenameResult { Renamed, Unchanged, Empty, Duplicate, NotFound }

    /// <summary>
    /// The to-do list: names of targets you want to shoot some day. It is kept with the board but has nothing to do with
    /// the plan: changing it never moves an event, never touches undo, and never raises <see cref="Changed"/>.
    /// </summary>
    public sealed partial class BoardEngine {

        public const int TodoNameMaxLength = 100;

        private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

        /// <summary>Trims the name, turns runs of spaces into one, and cuts it to the longest name allowed.</summary>
        public static string CleanTodoName(string? name) {
            var s = Spaces.Replace(name ?? "", " ").Trim();
            return s.Length <= TodoNameMaxLength ? s : s.Substring(0, TodoNameMaxLength).TrimEnd();
        }

        /// <summary>Names that differ only in case, spaces or punctuation ("M 31", "m31") are the same entry.</summary>
        private static string TodoKey(string name) {
            var key = TargetMatcher.Normalize(name);
            return key.Length > 0 ? key : name.Trim().ToLowerInvariant();
        }

        /// <summary>The list as shown: open entries newest first, then ticked ones, most recently ticked first.</summary>
        public List<TodoView> GetTodo() {
            lock (sync) {
                var byKey = new Dictionary<string, List<SequenceTarget>>();
                foreach (var t in targets) {
                    var key = TargetMatcher.Normalize(t.Name);
                    if (key.Length == 0) continue;
                    if (!byKey.TryGetValue(key, out var list)) byKey[key] = list = new List<SequenceTarget>();
                    list.Add(t);
                }

                return data.Todo
                    .OrderBy(x => x.DoneUtc != null)
                    .ThenByDescending(x => x.DoneUtc ?? x.AddedUtc)
                    .Select(x => {
                        var matches = byKey.TryGetValue(TargetMatcher.Normalize(x.Name), out var found)
                            // A standalone copy of a set's panel comes after the panel itself.
                            ? found.OrderBy(t => t.GroupId == null ? 1 : 0).ThenBy(t => t.SourceFile, StringComparer.OrdinalIgnoreCase).Select(t => new TodoMatch(t.Id, t.Name, t.SourceFile)).ToList()
                            : new List<TodoMatch>();
                        return new TodoView(x.Id, x.Name, x.AddedUtc, x.DoneUtc, matches);
                    })
                    .ToList();
            }
        }

        /// <summary>
        /// Adds a name to the top of the list. A name already on the list is not added twice; a ticked one with the same
        /// name is put back on the list instead.
        /// </summary>
        public TodoAddResult AddTodo(string? name, out string? id) {
            id = null;
            var clean = CleanTodoName(name);
            if (clean.Length == 0) return TodoAddResult.Empty;
            var key = TodoKey(clean);
            lock (sync) {
                var same = data.Todo.Where(x => TodoKey(x.Name) == key).ToList();
                var open = same.FirstOrDefault(x => x.DoneUtc == null);
                if (open != null) {
                    id = open.Id;
                    return TodoAddResult.AlreadyListed;
                }
                var done = same.OrderByDescending(x => x.DoneUtc).FirstOrDefault();
                if (done != null) {
                    done.DoneUtc = null;
                    done.AddedUtc = utcNow();
                    done.Name = clean;
                    id = done.Id;
                    SaveBoardLocked();
                    return TodoAddResult.Reopened;
                }
                var item = new TodoItem { Name = clean, AddedUtc = utcNow() };
                data.Todo.Insert(0, item);
                id = item.Id;
                SaveBoardLocked();
                return TodoAddResult.Added;
            }
        }

        public TodoRenameResult RenameTodo(string id, string? name) {
            var clean = CleanTodoName(name);
            if (clean.Length == 0) return TodoRenameResult.Empty;
            lock (sync) {
                var item = data.Todo.FirstOrDefault(x => x.Id == id);
                if (item == null) return TodoRenameResult.NotFound;
                if (item.Name == clean) return TodoRenameResult.Unchanged;
                var key = TodoKey(clean);
                if (item.DoneUtc == null && data.Todo.Any(x => x.Id != id && x.DoneUtc == null && TodoKey(x.Name) == key)) return TodoRenameResult.Duplicate;
                item.Name = clean;
                SaveBoardLocked();
                return TodoRenameResult.Renamed;
            }
        }

        /// <summary>Ticks an entry off, or puts it back. Returns false if the entry is gone or already so.</summary>
        public bool SetTodoDone(string id, bool done) {
            lock (sync) {
                var item = data.Todo.FirstOrDefault(x => x.Id == id);
                if (item == null || (item.DoneUtc != null) == done) return false;
                if (!done) {
                    // Putting back a name that is also on the list as an open entry would list it twice.
                    var key = TodoKey(item.Name);
                    if (data.Todo.Any(x => x.Id != id && x.DoneUtc == null && TodoKey(x.Name) == key)) return false;
                }
                item.DoneUtc = done ? utcNow() : null;
                SaveBoardLocked();
                return true;
            }
        }

        public bool RemoveTodo(string id) {
            lock (sync) {
                if (data.Todo.RemoveAll(x => x.Id == id) == 0) return false;
                SaveBoardLocked();
                return true;
            }
        }

        /// <summary>Removes every ticked entry; returns how many.</summary>
        public int ClearDoneTodo() {
            lock (sync) {
                int removed = data.Todo.RemoveAll(x => x.DoneUtc != null);
                if (removed > 0) SaveBoardLocked();
                return removed;
            }
        }
    }
}
