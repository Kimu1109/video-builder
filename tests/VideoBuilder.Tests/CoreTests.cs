using VideoBuilder.Core;
using VideoBuilder.Editing;

namespace VideoBuilder.Tests;

public class AnimatedValueTests
{
    [Fact]
    public void Linear_interpolates_between_section_ends()
    {
        var v = new AnimatedValue { Values = { [0] = 0, [1] = 100 }, Mode = MovementMode.Linear };
        var bounds = new[] { 0, 100 };
        Assert.Equal(0, v.Evaluate(bounds, 0));
        Assert.Equal(50, v.Evaluate(bounds, 50), 6);
        Assert.Equal(100, v.Evaluate(bounds, 100), 6);
    }

    [Fact]
    public void None_keeps_the_left_value_of_each_section()
    {
        var v = new AnimatedValue { Values = new() { 10, 20, 30 } };
        var bounds = new[] { 0, 50, 100 };
        Assert.Equal(10, v.Evaluate(bounds, 49));
        Assert.Equal(20, v.Evaluate(bounds, 50));
        Assert.Equal(20, v.Evaluate(bounds, 100));
    }

    [Fact]
    public void IgnoreMid_uses_first_and_last_values()
    {
        var v = new AnimatedValue { Values = new() { 0, 999, 100 }, Mode = MovementMode.IgnoreMid };
        Assert.Equal(50, v.Evaluate(new[] { 0, 10, 100 }, 50), 6);
    }

    [Fact]
    public void Accel_starts_slow_and_decel_ends_slow()
    {
        var bounds = new[] { 0, 100 };
        var accel = new AnimatedValue { Values = new() { 0, 100 }, Mode = MovementMode.Linear, Accel = true };
        var decel = new AnimatedValue { Values = new() { 0, 100 }, Mode = MovementMode.Linear, Decel = true };
        Assert.True(accel.Evaluate(bounds, 50) < 50);
        Assert.True(decel.Evaluate(bounds, 50) > 50);
    }

    [Fact]
    public void Repeat_goes_back_and_forth()
    {
        var v = new AnimatedValue { Values = new() { 0, 10 }, Mode = MovementMode.Repeat, Interval = 10 };
        var bounds = new[] { 0, 100 };
        Assert.Equal(10, v.Evaluate(bounds, 10), 6);
        Assert.Equal(0, v.Evaluate(bounds, 20), 6);
        Assert.Equal(5, v.Evaluate(bounds, 25), 6);
    }

    [Fact]
    public void Repeat_uses_any_interval()
    {
        // 一覧にない半端な間隔 (片道 7 フレーム = 周期 14 フレーム) でも往復する
        var v = new AnimatedValue { Values = new() { 0, 70 }, Mode = MovementMode.Repeat, Interval = 7 };
        var bounds = new[] { 0, 100 };
        Assert.Equal(30, v.Evaluate(bounds, 3), 6);
        Assert.Equal(70, v.Evaluate(bounds, 7), 6);
        Assert.Equal(40, v.Evaluate(bounds, 10), 6);
        Assert.Equal(0, v.Evaluate(bounds, 14), 6);
        Assert.Equal(30, v.Evaluate(bounds, 17), 6);
    }
}

public class TimelineObjectTests
{
    private static TimelineObject Shape(int start = 0, int length = 100)
        => ObjectFactory.Create(EffectRegistry.Shape, 0, start, length);

    [Fact]
    public void Adding_a_keyframe_keeps_the_motion_unchanged()
    {
        var o = Shape();
        var x = o.Draw!.Tracks["x"];
        x.Mode = MovementMode.Linear; x.Values[0] = 0; x.Values[1] = 99;
        double before = x.Evaluate(o.Bounds, 70);
        Assert.True(o.AddKeyFrame(33));
        Assert.Equal(3, x.Values.Count);
        Assert.Equal(33, x.Values[1], 6);
        Assert.Equal(before, x.Evaluate(o.Bounds, 70), 6);
    }

    [Fact]
    public void Removing_a_keyframe_restores_value_count()
    {
        var o = Shape();
        o.AddKeyFrame(50);
        o.RemoveKeyFrameAt(0);
        Assert.Empty(o.KeyFrames);
        Assert.All(o.Effects.SelectMany(e => e.Tracks.Values), v => Assert.Equal(2, v.Values.Count));
    }

    [Fact]
    public void Split_makes_two_adjacent_objects_with_continuous_values()
    {
        var o = Shape(10, 100);
        var x = o.Draw!.Tracks["x"];
        x.Mode = MovementMode.Linear; x.Values[0] = 0; x.Values[1] = 99;
        var second = o.SplitAt(60)!;
        Assert.Equal(59, o.End);
        Assert.Equal(60, second.Start);
        Assert.Equal(109, second.End);
        Assert.Equal(50, second.SourceOffsetFrames);
        Assert.Equal(o.Draw!.Tracks["x"].Values[^1], second.Draw!.Tracks["x"].Values[0], 6);
        Assert.Equal(99, second.Draw!.Tracks["x"].Values[^1], 6);
    }

    [Fact]
    public void Moving_shifts_keyframes_and_shrinking_drops_outside_ones()
    {
        var o = Shape(0, 100);
        o.AddKeyFrame(20); o.AddKeyFrame(80);
        o.SetRange(10, 109);
        Assert.Equal(new[] { 30, 90 }, o.KeyFrames);
        o.SetRange(10, 50);
        Assert.Equal(new[] { 30 }, o.KeyFrames);
        Assert.All(o.Effects.SelectMany(e => e.Tracks.Values), v => Assert.Equal(3, v.Values.Count));
    }
}

public class SerializationTests
{
    [Fact]
    public void Project_round_trips_through_file()
    {
        var p = new Project();
        p.Settings.FrameRate = "30000/1001";
        var o = ObjectFactory.Create(EffectRegistry.Text, 3, 30, 90);
        o.Main.Values["text"] = "こんにちは";
        o.AddKeyFrame(60);
        o.Draw!.Tracks["x"].Mode = MovementMode.Curve;
        ObjectFactory.AddFilter(o, "filter.blur");
        p.Root.Objects.Add(o);
        p.Root.EditLayer(2).Visible = false;

        var path = Path.Combine(Path.GetTempPath(), $"vb-test-{Guid.NewGuid():N}.vbproj");
        try
        {
            ProjectSerializer.Save(p, path);
            var q = ProjectSerializer.Load(path);
            Assert.Equal("30000/1001", q.Settings.FrameRate);
            var r = Assert.Single(q.Root.Objects);
            Assert.Equal("こんにちは", r.Main.GetString("text"));
            Assert.Equal(new[] { 60 }, r.KeyFrames);
            Assert.Equal(MovementMode.Curve, r.Draw!.Tracks["x"].Mode);
            Assert.Equal(3, r.Effects.Count);
            Assert.False(q.Root.GetLayer(2).Visible);
            Assert.Equal(ProjectSerializer.ToJson(p), ProjectSerializer.ToJson(q));
        }
        finally { File.Delete(path); }
    }
}

public class EditorSessionTests
{
    [Fact]
    public void Undo_and_redo_restore_objects()
    {
        var s = new EditorSession();
        s.AddObject(EffectRegistry.Shape, 0, 0, 30);
        s.AddObject(EffectRegistry.Text, 0, 40, 30);
        Assert.Equal(2, s.Scene.Objects.Count);
        s.Undo();
        Assert.Single(s.Scene.Objects);
        s.Redo();
        Assert.Equal(2, s.Scene.Objects.Count);
        Assert.True(s.IsDirty);
    }

    [Fact]
    public void New_object_goes_to_a_lower_layer_when_the_spot_is_taken()
    {
        var s = new EditorSession();
        s.AddObject(EffectRegistry.Shape, 0, 0, 100);
        var second = s.AddObject(EffectRegistry.Shape, 0, 50, 100)!;
        Assert.Equal(1, second.Layer);
    }

    [Fact]
    public void New_object_is_shortened_to_fit_before_the_next_one()
    {
        var s = new EditorSession();
        s.AddObject(EffectRegistry.Shape, 0, 50, 100);
        var o = s.AddObject(EffectRegistry.Shape, 0, 0, 100)!;
        Assert.Equal(0, o.Layer);
        Assert.Equal(49, o.End);
    }

    [Fact]
    public void Video_with_audio_creates_a_linked_pair_that_is_deleted_together()
    {
        var s = new EditorSession();
        var v = s.AddMediaFile("/tmp/a.mp4", 0, 0, 90, hasAudio: true)!;
        Assert.Equal(2, s.Scene.Objects.Count);
        Assert.NotNull(v.GroupId);
        s.DeleteSelected();
        Assert.Empty(s.Scene.Objects);
        s.Undo();
        Assert.Equal(2, s.Scene.Objects.Count);
    }

    [Fact]
    public void Drag_edit_is_a_single_undo_step_and_cancel_restores()
    {
        var s = new EditorSession();
        var o = s.AddObject(EffectRegistry.Shape, 0, 0, 30)!;
        s.BeginEdit("移動");
        for (int i = 1; i <= 10; i++) { s.Scene.Find(o.Id)!.SetRange(i, i + 29); s.NotifyChanged(); }
        s.CommitEdit();
        Assert.Equal(10, s.Scene.Find(o.Id)!.Start);
        s.Undo();
        Assert.Equal(0, s.Scene.Find(o.Id)!.Start);

        s.BeginEdit("移動");
        s.Scene.Find(o.Id)!.SetRange(5, 34);
        s.CancelEdit();
        Assert.Equal(0, s.Scene.Find(o.Id)!.Start);
    }

    [Fact]
    public void Duplicate_places_a_copy_right_after_the_selection()
    {
        var s = new EditorSession();
        var o = s.AddObject(EffectRegistry.Shape, 2, 10, 30)!;
        s.DuplicateSelected();
        var copy = Assert.Single(s.Scene.Objects, x => x.Id != o.Id);
        Assert.Equal((2, 40, 69), (copy.Layer, copy.Start, copy.End));
        Assert.Equal(copy.Id, s.Primary!.Id);
    }

    [Fact]
    public void Ripple_delete_closes_the_gap_on_the_same_layer_and_keeps_linked_audio_in_sync()
    {
        var s = new EditorSession();
        var a = s.AddMediaFile("/tmp/a.mp4", 0, 0, 30, hasAudio: true)!;
        var b = s.AddMediaFile("/tmp/b.mp4", 0, 30, 30, hasAudio: true)!;
        var other = s.AddObject(EffectRegistry.Shape, 5, 40, 10)!;   // 別のレイヤーは動かさない
        var bAudio = s.Scene.Objects.Single(x => x.GroupId == b.GroupId && x.Id != b.Id);
        s.Select(a.Id);
        s.DeleteSelectedAndClose();
        Assert.Equal(0, s.Scene.Find(b.Id)!.Start);
        Assert.Equal(0, s.Scene.Find(bAudio.Id)!.Start);
        Assert.Equal(40, s.Scene.Find(other.Id)!.Start);
        Assert.Equal(3, s.Scene.Objects.Count);
        s.Undo();
        Assert.Equal(30, s.Scene.Find(b.Id)!.Start);
    }

    [Fact]
    public void Paste_insert_pushes_later_objects_back()
    {
        var s = new EditorSession();
        var a = s.AddObject(EffectRegistry.Shape, 0, 0, 20)!;
        var b = s.AddObject(EffectRegistry.Shape, 0, 20, 20)!;
        s.Select(a.Id);
        s.CopySelected();
        Assert.True(s.PasteInsert(0, 20));
        Assert.Equal(40, s.Scene.Find(b.Id)!.Start);
        Assert.Equal(3, s.Scene.Objects.Count(o => o.Layer == 0));
    }

    [Fact]
    public void Inserting_and_deleting_layers_shift_objects_layer_settings_and_parent_numbers()
    {
        var s = new EditorSession();
        var parent = s.AddObject(EffectRegistry.Shape, 2, 0, 30)!;
        var child = s.AddObject(EffectRegistry.Shape, 4, 0, 30)!;
        s.Edit("親", () => s.Scene.Find(child.Id)!.Draw!.Tracks["parent"].Values[0] = 3);   // レイヤー 3 (0 始まりで 2)
        s.RenameLayer(2, "背景");
        Assert.True(s.InsertLayer(1));
        Assert.Equal(3, s.Scene.Find(parent.Id)!.Layer);
        Assert.Equal(5, s.Scene.Find(child.Id)!.Layer);
        Assert.Equal(4, s.Scene.Find(child.Id)!.Draw!.Tracks["parent"].Values[0]);
        Assert.Equal("背景", s.Scene.GetLayer(3).Name);

        s.DeleteLayer(3);   // 親のレイヤーを消す
        Assert.Null(s.Scene.Find(parent.Id));
        Assert.Equal(4, s.Scene.Find(child.Id)!.Layer);
        Assert.Equal(0, s.Scene.Find(child.Id)!.Draw!.Tracks["parent"].Values[0]);
        Assert.Equal("", s.Scene.GetLayer(3).Name);
    }

    [Fact]
    public void Rescaling_frames_keeps_time_and_adjacent_objects_do_not_overlap()
    {
        var p = new Project();
        var scene = p.Scenes[0];
        var a = new TimelineObject { Layer = 0, Start = 0, End = 29, KeyFrames = { 15 } };
        var b = new TimelineObject { Layer = 0, Start = 30, End = 44, SourceOffsetFrames = 10 };
        scene.Objects.Add(a); scene.Objects.Add(b);
        scene.RangeEnd = 44;
        p.RescaleFrames(60.0 / 30);
        Assert.Equal((0, 59), (a.Start, a.End));
        Assert.Equal(new[] { 30 }, a.KeyFrames);
        Assert.Equal((60, 89, 20), (b.Start, b.End, b.SourceOffsetFrames));
        Assert.Equal(89, scene.RangeEnd);

        p.RescaleFrames(24.0 / 60);   // 割り切れないときも、隣り合うものは重ならない
        Assert.Equal(a.End + 1, b.Start);
    }

    [Fact]
    public void Edit_that_changes_nothing_leaves_no_undo_step_and_no_unsaved_mark()
    {
        var s = new EditorSession();
        var o = s.AddObject(EffectRegistry.Shape, 0, 0, 30)!;
        s.History.MarkSaved();
        // 置けない所へのドラッグのように、動かしてから元の位置に戻した
        s.BeginEdit("オブジェクトの移動");
        s.Scene.Find(o.Id)!.SetRange(10, 39); s.NotifyChanged();
        s.Scene.Find(o.Id)!.SetRange(0, 29); s.NotifyChanged();
        s.CommitEdit();
        Assert.False(s.IsDirty);
        Assert.Equal("オブジェクトの追加", s.History.UndoDescription);

        // 設定だけ変えたときは、履歴に残る
        s.Edit("グリッドの設定", () => s.Project.Grid.Bpm = 90);
        Assert.True(s.IsDirty);
        s.Undo();
        Assert.Equal(120, s.Project.Grid.Bpm);
        Assert.False(s.IsDirty);
    }

    [Fact]
    public void Copy_paste_creates_new_ids()
    {
        var s = new EditorSession();
        var o = s.AddObject(EffectRegistry.Shape, 0, 0, 30)!;
        s.CopySelected();
        s.Paste(0, 100);
        Assert.Equal(2, s.Scene.Objects.Count);
        Assert.Equal(2, s.Scene.Objects.Select(x => x.Id).Distinct().Count());
        Assert.Contains(s.Scene.Objects, x => x.Start == 100 && x.Layer == 0);
    }

    [Fact]
    public void Saved_marker_tracks_dirty_state()
    {
        var s = new EditorSession();
        Assert.False(s.IsDirty);
        s.AddObject(EffectRegistry.Shape, 0, 0, 30);
        Assert.True(s.IsDirty);
        s.History.MarkSaved();
        Assert.False(s.IsDirty);
        s.Undo();
        Assert.True(s.IsDirty);
    }
}

public class ProjectMediaTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vb-pm-{Guid.NewGuid():N}");

    public ProjectMediaTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string Touch(string relative, string content = "x")
    {
        var path = Path.GetFullPath(Path.Combine(_dir, relative));   // Windows では区切りを \ にそろえる (見つけたファイルのパスと比べる)
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static Project WithImages(params string[] files)
    {
        var p = new Project();
        int layer = 0;
        foreach (var f in files)
        {
            var o = ObjectFactory.Create(EffectRegistry.Image, layer++, 0, 30);
            o.Main.Values["file"] = f;
            p.Root.Objects.Add(o);
        }
        return p;
    }

    [Fact]
    public void Missing_files_are_found_and_relinked_from_a_folder()
    {
        var real = Touch("new/deep/a.png");
        var p = WithImages(Path.Combine(_dir, "old", "a.png"), Path.Combine(_dir, "old", "gone.png"));
        Assert.Equal(2, ProjectMedia.FindMissing(p).Count);
        Assert.Equal(1, ProjectMedia.RelinkFromFolder(p, Path.Combine(_dir, "new")));
        Assert.Equal(real, p.Root.Objects[0].Main.GetString("file"));
        Assert.Single(ProjectMedia.FindMissing(p));
    }

    [Fact]
    public void A_project_moved_together_with_its_media_still_opens()
    {
        var img = Touch("work/media/a.png");
        var proj = Path.Combine(_dir, "work", "p.vbproj");
        ProjectSerializer.Save(WithImages(img), proj);
        Directory.Move(Path.Combine(_dir, "work"), Path.Combine(_dir, "moved"));
        var q = ProjectSerializer.Load(Path.Combine(_dir, "moved", "p.vbproj"));
        Assert.Equal(Path.Combine(_dir, "moved", "media", "a.png"), q.Root.Objects[0].Main.GetString("file"));
        Assert.Empty(ProjectMedia.FindMissing(q));
    }

    [Fact]
    public void Saving_does_not_change_the_project()
    {
        var img = Touch("work/media/a.png");
        var p = WithImages(img);
        ProjectSerializer.Save(p, Path.Combine(_dir, "work", "p.vbproj"));
        Assert.Empty(p.MediaPaths);                                       // 相対パスの表は、保存したファイルにだけ入る
        var q = ProjectSerializer.Load(Path.Combine(_dir, "work", "p.vbproj"));
        Assert.Equal(Path.Combine("media", "a.png"), q.MediaPaths[img]);

        // 保存に失敗しても (フォルダがない)、プロジェクトはそのまま
        Assert.ThrowsAny<IOException>(() => ProjectSerializer.Save(q, Path.Combine(_dir, "nowhere", "sub", "p.vbproj")));
        Assert.Equal(Path.Combine("media", "a.png"), q.MediaPaths[img]);
        // 別の場所に保存しても、読み込んだときの表は変わらない
        ProjectSerializer.Save(q, Path.Combine(_dir, "p2.vbproj"));
        Assert.Equal(Path.Combine("media", "a.png"), q.MediaPaths[img]);
        Assert.Equal(Path.Combine("work", "media", "a.png"), ProjectSerializer.Load(Path.Combine(_dir, "p2.vbproj")).MediaPaths[img]);
    }

    [Fact]
    public void Collect_copies_media_and_keeps_same_named_files_apart()
    {
        var a1 = Touch("one/a.png", "first");
        var a2 = Touch("two/a.png", "second!");
        var p = WithImages(a1, a2, a1);
        var target = Path.Combine(_dir, "collected");
        Assert.Equal(2, ProjectMedia.Collect(p, target));
        var files = p.Root.Objects.Select(o => o.Main.GetString("file")).ToList();
        Assert.All(files, f => Assert.StartsWith(target, f));
        Assert.Equal(files[0], files[2]);
        Assert.NotEqual(files[0], files[1]);
        Assert.Equal("first", File.ReadAllText(files[0]));
        Assert.Equal("second!", File.ReadAllText(files[1]));
        Assert.Equal(0, ProjectMedia.Collect(p, target));     // 2 回目は何もコピーしない
    }
}

public class AliasAndRangeTests
{
    [Fact]
    public void Alias_round_trips_and_is_inserted_at_the_requested_place()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"vb-alias-{Guid.NewGuid():N}");
        try
        {
            var s = new EditorSession();
            var t = s.AddObject(EffectRegistry.Text, 3, 100, 60)!;
            t.Main.Values["text"] = "見出し";
            ObjectFactory.AddFilter(t, "filter.border");
            t.AddKeyFrame(130);
            var store = new AliasStore(dir);
            store.Save("見出し/テロップ", new[] { t });
            Assert.Equal(new[] { "見出し_テロップ" }, store.List());

            var loaded = store.Load("見出し/テロップ");
            Assert.Equal(0, loaded[0].Start);
            Assert.Equal(new[] { 30 }, loaded[0].KeyFrames);
            Assert.Equal(1, s.Insert(loaded, 0, 500, "プリセットの追加"));
            var added = s.Primary!;
            Assert.Equal((0, 500, 559), (added.Layer, added.Start, added.End));
            Assert.Equal("見出し", added.Main.GetString("text"));
            Assert.Equal(3, added.Effects.Count);
            Assert.NotEqual(t.Id, added.Id);
            s.Undo();
            Assert.Single(s.Scene.Objects);
            store.Delete("見出し/テロップ");
            Assert.Empty(store.List());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Export_range_defaults_to_the_whole_scene_and_is_undoable()
    {
        var s = new EditorSession();
        s.AddObject(EffectRegistry.Shape, 0, 0, 100);
        Assert.Equal((0, 99), s.EffectiveRange);
        s.SetRange(20, null);
        s.SetRange(s.Scene.RangeStart, 59);
        Assert.Equal((20, 59), s.EffectiveRange);
        s.SetRange(80, 30);                                  // 逆順は入れ替える
        Assert.Equal((30, 80), s.EffectiveRange);
        s.Undo();
        Assert.Equal((20, 59), s.EffectiveRange);
        var q = ProjectSerializer.FromJson(ProjectSerializer.ToJson(s.Project));
        Assert.Equal(20, q.Root.RangeStart);
    }
}

public class SnapshotReuseTests
{
    [Fact]
    public void Read_snapshot_is_shared_until_something_changes_and_is_never_the_live_project()
    {
        var s = new EditorSession();
        var o = s.AddObject(EffectRegistry.Shape, 0, 0, 30)!;
        var a = s.SnapshotForRead();
        Assert.NotSame(s.Project, a);
        Assert.Same(a, s.SnapshotForRead());                     // 変更がなければ複製し直さない

        // 編集しても、渡し済みの複製は変わらない
        s.Edit("move", () => s.Scene.Find(o.Id)!.SetRange(10, 39));
        Assert.Equal(0, a.Root.Objects[0].Start);
        var b = s.SnapshotForRead();
        Assert.NotSame(a, b);
        Assert.Equal(10, b.Root.Objects[0].Start);

        // 編集の途中は、その時点の内容を返す
        s.BeginEdit("drag");
        s.Scene.Find(o.Id)!.SetRange(20, 49);
        Assert.Equal(20, s.SnapshotForRead().Root.Objects[0].Start);
        s.CancelEdit();
        Assert.Equal(10, s.Scene.Find(o.Id)!.Start);
        Assert.Equal(10, s.SnapshotForRead().Root.Objects[0].Start);

        // 履歴に残さない変更 (NotifyChanged) のあとは作り直す
        s.Scene.Find(o.Id)!.Enabled = false;
        s.NotifyChanged();
        Assert.False(s.SnapshotForRead().Root.Objects[0].Enabled);
    }

    [Fact]
    public void While_dragging_only_the_reported_objects_are_compared_and_undo_still_sees_every_change()
    {
        var s = new EditorSession();
        var moved = s.AddObject(EffectRegistry.Shape, 0, 0, 30)!;
        var other = s.AddObject(EffectRegistry.Shape, 1, 0, 30)!;
        s.BeginEdit("drag");
        s.Scene.Find(moved.Id)!.SetRange(10, 39);
        s.NotifyChanged(new[] { s.Scene.Find(moved.Id)! });
        var a = s.SnapshotForRead();
        Assert.Equal(10, a.Root.Find(moved.Id)!.Start);              // 知らされたものは今の内容
        s.Scene.Find(moved.Id)!.SetRange(20, 49);
        s.NotifyChanged(new[] { s.Scene.Find(moved.Id)! });
        var b = s.SnapshotForRead();
        Assert.Equal(20, b.Root.Find(moved.Id)!.Start);
        Assert.Same(a.Root.Find(other.Id), b.Root.Find(other.Id));    // ほかは「編集前」の複製を使い回す
        Assert.NotSame(s.Scene.Find(other.Id), b.Root.Find(other.Id)); // 生きているモデルそのものは渡さない

        // 知らせずに書き換えたもの: どれが変わったか分からない知らせ (NotifyChanged()) のあとは、すべて比べる
        s.Scene.Find(other.Id)!.SetRange(5, 34);
        s.NotifyChanged();
        Assert.Equal(5, s.SnapshotForRead().Root.Find(other.Id)!.Start);
        s.CommitEdit();

        // 確定ではいつもすべて比べるので、取り消せば両方とも元に戻る
        s.Undo();
        Assert.Equal(0, s.Scene.Find(moved.Id)!.Start);
        Assert.Equal(0, s.Scene.Find(other.Id)!.Start);
    }

    [Fact]
    public void Undo_chain_stays_correct_when_snapshots_are_reused_between_edits()
    {
        var s = new EditorSession();
        var o = s.AddObject(EffectRegistry.Shape, 0, 0, 30)!;
        for (int i = 1; i <= 5; i++) { int start = i * 10; s.Edit("move", () => s.Scene.Find(o.Id)!.SetRange(start, start + 29)); }
        s.SnapshotForRead();
        s.BeginEdit("cancelled"); s.Scene.Find(o.Id)!.SetRange(500, 529); s.CancelEdit();
        s.Edit("after cancel", () => s.Scene.Find(o.Id)!.SetRange(60, 89));
        var seen = new List<int>();
        while (s.History.CanUndo) { s.Undo(); if (s.Scene.Objects.Count > 0) seen.Add(s.Scene.Objects[0].Start); }
        Assert.Equal(new[] { 50, 40, 30, 20, 10, 0 }, seen);
        for (int i = 0; i < 7; i++) s.Redo();
        Assert.Equal(60, s.Scene.Objects[0].Start);
        s.Undo();
        s.Edit("branch", () => s.Scene.Objects[0].SetRange(77, 106));   // やり直しを捨てて別の編集
        s.Undo();
        Assert.Equal(50, s.Scene.Objects[0].Start);
    }

    [Fact]
    public void Grid_changes_are_undoable()
    {
        var s = new EditorSession();
        s.Edit("grid", () => s.Project.Grid = new GridSettings { Mode = GridMode.Bpm, Bpm = 150 });
        s.Undo();
        Assert.Equal(GridMode.Time, s.Project.Grid.Mode);
        s.Redo();
        Assert.Equal(150, s.Project.Grid.Bpm);
    }
}

public class SharedHistoryTests
{
    [Fact]
    public void History_snapshots_share_unchanged_objects_and_keep_their_own_content()
    {
        var s = new EditorSession();
        s.Edit("many", () => { for (int i = 0; i < 50; i++) s.Scene.Objects.Add(ObjectFactory.Create(EffectRegistry.Shape, i, 0, 30)); });
        var first = s.SnapshotForRead();
        var target = s.Scene.Objects[7].Id;
        s.Edit("move one", () => s.Scene.Find(target)!.SetRange(100, 129));
        var second = s.SnapshotForRead();

        // 動かしたオブジェクト以外は、同じインスタンスを共有している
        int shared = second.Root.Objects.Count(o => first.Root.Objects.Any(f => ReferenceEquals(f, o)));
        Assert.Equal(49, shared);
        Assert.Equal(0, first.Root.Find(target)!.Start);       // 前の複製は、前の内容のまま
        Assert.Equal(100, second.Root.Find(target)!.Start);

        // 取り消し・やり直しで、共有していても正しい内容に戻る
        s.Edit("param", () => s.Scene.Find(target)!.Draw!.Tracks["x"].Values[0] = 42);
        s.Undo();
        Assert.Equal(0, s.Scene.Find(target)!.Draw!.Tracks["x"].Values[0]);
        s.Undo();
        Assert.Equal(0, s.Scene.Find(target)!.Start);
        s.Redo(); s.Redo();
        Assert.Equal((100, 42.0), (s.Scene.Find(target)!.Start, s.Scene.Find(target)!.Draw!.Tracks["x"].Values[0]));
        // 生きているプロジェクトは、どの複製ともインスタンスを共有しない (書き換えても履歴が壊れない)
        Assert.DoesNotContain(s.Scene.Objects, o => first.Root.Objects.Any(f => ReferenceEquals(f, o)) || second.Root.Objects.Any(f => ReferenceEquals(f, o)));
    }

    [Fact]
    public void Content_comparison_notices_every_kind_of_change()
    {
        var a = ObjectFactory.Create(EffectRegistry.Text, 0, 0, 30);
        ObjectFactory.AddFilter(a, "filter.blur");
        a.AddKeyFrame(10);
        Assert.True(TimelineObject.SameContent(a, a.Clone()));
        var changes = new Action<TimelineObject>[]
        {
            o => o.Layer = 3, o => o.Start = 1, o => o.End = 40, o => o.Enabled = false, o => o.GroupId = "g", o => o.SourceOffsetFrames = 2,
            o => o.KeyFrames[0] = 11, o => o.Effects[1].Enabled = false, o => o.Main.Values["text"] = "x",
            o => o.Draw!.Tracks["x"].Values[1] = 5, o => o.Draw!.Tracks["x"].Mode = MovementMode.Linear, o => o.Draw!.Tracks["x"].Accel = true,
            o => o.Draw!.Tracks["x"].Interval = 3, o => o.Draw!.Tracks["x"].Custom = "c", o => o.Effects.RemoveAt(1),
        };
        foreach (var change in changes)
        {
            var b = a.Clone();
            change(b);
            Assert.False(TimelineObject.SameContent(a, b));
        }
    }
}


public class SafeFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vb-safefile-{Guid.NewGuid():N}");

    public SafeFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Replaces_the_file_and_leaves_no_temporary_file()
    {
        var path = Path.Combine(_dir, "a.vbproj");
        File.WriteAllText(path, "old");
        SafeFile.Write(path, s => s.Write("new"u8));
        Assert.Equal("new", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Failure_while_writing_keeps_the_original_and_removes_the_temporary_file()
    {
        var path = Path.Combine(_dir, "a.vbproj");
        File.WriteAllText(path, "old");
        Assert.Throws<IOException>(() => SafeFile.Write(path, s =>
        {
            s.Write("half"u8);
            throw new IOException("disk full");
        }));
        Assert.Equal("old", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Project_saved_twice_is_readable_and_leaves_no_temporary_file()
    {
        var path = Path.Combine(_dir, "p" + ProjectSerializer.Extension);
        var p = new Project();
        p.Root.Objects.Add(ObjectFactory.Create(EffectRegistry.Shape, 0, 0, 30));
        ProjectSerializer.Save(p, path);
        p.Root.Objects.Add(ObjectFactory.Create(EffectRegistry.Shape, 1, 0, 30));
        ProjectSerializer.Save(p, path);
        Assert.Equal(2, ProjectSerializer.Load(path).Root.Objects.Count);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }
}

public class ZipLimitsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vb-ziplimits-{Guid.NewGuid():N}");

    public ZipLimitsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>name に、size バイトの空白 (よく縮む) を入れた ZIP を作る。</summary>
    private string Zip(string file, string name, long size)
    {
        var path = Path.Combine(_dir, file);
        using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        using var s = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Fastest).Open();
        var chunk = new byte[1 << 20];
        Array.Fill(chunk, (byte)' ');
        for (long done = 0; done < size; done += chunk.Length) s.Write(chunk, 0, (int)Math.Min(chunk.Length, size - done));
        return path;
    }

    [Fact]
    public void Project_that_expands_too_much_is_refused_without_reading_it()
    {
        var path = Zip("bomb.vbproj", "project.json", ZipLimits.Json + 1);
        Assert.True(new FileInfo(path).Length < 4 * 1024 * 1024);          // ファイルは小さい
        long before = GC.GetAllocatedBytesForCurrentThread();
        var ex = Assert.Throws<InvalidDataException>(() => ProjectSerializer.Load(path));
        Assert.Contains("project.json", ex.Message);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 64 * 1024 * 1024, "展開してから断った");
    }

    [Fact]
    public void Template_with_a_huge_meta_is_listed_as_unreadable()
    {
        var path = Zip("bomb" + TemplatePackage.Extension, "meta.json", ZipLimits.Meta + 1);
        Assert.Null(TemplatePackage.ReadMeta(path));
        Assert.Throws<InvalidDataException>(() => TemplatePackage.Load(path));
    }

    [Fact]
    public void Size_written_in_the_zip_is_not_trusted()
    {
        // 項目に書かれた展開後の大きさ (ローカルヘッダーと中央ディレクトリ) を 10 バイトに書き換える。中身は 1MB
        var path = Zip("lie.zip", "a.json", 1 << 20);
        var bytes = File.ReadAllBytes(path);
        for (int i = 0; i + 4 <= bytes.Length; i++)
        {
            uint sig = BitConverter.ToUInt32(bytes, i);
            int at = sig == 0x04034b50 ? i + 22 : sig == 0x02014b50 ? i + 24 : -1;   // ローカルヘッダー / 中央ディレクトリ
            if (at >= 0) BitConverter.GetBytes(10u).CopyTo(bytes, at);
        }
        File.WriteAllBytes(path, bytes);

        using var zip = System.IO.Compression.ZipFile.OpenRead(path);
        var entry = zip.GetEntry("a.json")!;
        Assert.Equal(10, entry.Length);
        // 上限を超えて展開されることはない (例外になるか、書かれた大きさで止まる)
        try { Assert.True(ZipLimits.ReadText(entry, 1000).Length <= 1000); }
        catch (InvalidDataException) { }
    }

    [Fact]
    public void Small_entries_are_read_as_before()
    {
        var path = Zip("ok.zip", "a.json", 3000);
        using var zip = System.IO.Compression.ZipFile.OpenRead(path);
        Assert.Equal(3000, ZipLimits.ReadText(zip.GetEntry("a.json")!, 3000).Length);
        Assert.Throws<InvalidDataException>(() => ZipLimits.ReadBytes(zip.GetEntry("a.json")!, 2999));
    }
}
